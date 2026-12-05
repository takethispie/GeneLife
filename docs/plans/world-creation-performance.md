# Cold world generation — the plan, and what landed

**Status:** done on `perf/takethispie/cold-worldgen-hot-paths` (2026-12-05).
**Scope:** `PopulationGenerator.Generate` and the `WorldMap` lookups it drives — the seconds between
"create world" and a playable town, not the tick loop.

> **A note on this document.** It was written as the plan for this card before anything was
> measured, and it is now the record of what was measured and what landed. The plan's suspicions are
> kept where they were written, each followed in place by the measurement's verdict on it, because
> the gap between the two is the useful part: the hotspot the plan named and the hotspot the clock
> found were not the same one. A figure is attributed to the plan only where it is labelled as the
> plan's; every other number below was measured on this tree.

## What was observed

Before any profile, this is what a fresh database did. A fresh `POST /api/simulation/start` on an
empty database spends minutes in `GeneratePopulation`: 6+ minutes of one pegged core, killed by
tooling at 564 s. While it runs, every authenticated
endpoint — `/api/map/manifest` included — is unresponsive, because generation holds the engine's
write lock and the Wolverine pipeline behind it. `/health` still answers 200, so the server looks
alive and the client looks broken.

- The log line `Creating the world's content: 2500 genoses on map world (16000x16000, seed 1)` is
  the last line before the stall.
- The API process sat at ~85 % of one core for the whole window (370 s CPU over ~6 min wall).
- `POST /api/simulation/start` never returned; `GET /api/map/manifest` with a valid token timed out
  at 90 s. Both are the same fact: the message pipeline is blocked behind generation.
- Two independent databases (the dev one and a throwaway `genelife_cfgtest`) behaved identically, so
  it is not a corrupted world.

## The headline

| | before | after |
|---|---|---|
| population generation, 300 genoses, seed 1, product extent (16 000²) | **870 509 ms** (14.5 min) | **1 583 ms** |
| — of which `EnsureCompanies` | 869 059 ms (99.8 %) | 130 ms |
| population generation, 2 500 genoses, seed 1 | **did not finish** — killed at 2 129 s CPU, still inside `EnsureCompanies` | **4 124 ms** |
| map generation (`MapContext.Generate`, unchanged) | 20.3 s | 20.3 s |
| generated world | — | **byte-identical** (see below) |

The pre-change 2 500 number is a lower bound, not a measurement: the run was stopped after 35
minutes of CPU. At 300 genoses the baseline spends 58 s per company in the site search, and 2 500
genoses asks for 123 companies, so the honest expectation for the old code at 2 500 is ~2 hours.
The plan's 564 s baseline is not reproducible on this tree; the phase breakdown says why — it is
not the placement loop the plan suspected, it is the lot lookup inside it.

## Where the time goes — as suspected, and what the clock found

`SimulationManager.StartSimulation` → `SimulationEngine.GeneratePopulation` →
`PopulationGenerator.Generate` (`Genelife.Application/Services/PopulationGenerator.cs:87`). Inside
it, three loops have the shape "for each item, walk everything again", plus one bounded suspect.
All four were read off the code, with no profile behind them yet; each is followed here by the
verdict the measurement returned.

### 1. Placement re-walks every lot from the beginning — half right, and not the half that cost

`WorldMap.TryChooseAnchor` (`Genelife.Domain/Map/WorldMap.cs:455`) iterates
`LotsInPlacementOrder(preferred)` (`:97`) from the FIRST lot on every call, and only rejects a lot
inside the walk (`IsReserved`, `CanFit`, `frontageLots`, then `TryLotAnchors` → `CanPlace`).
`Place` (`:267`) calls `ReleaseLot` (`:426`) after a successful placement, so the lot stays in the
list while its tiles become occupied — every later placement re-tests it and fails. A fresh
2 500-genos world places ~2 000 housing units/properties plus ~120 offices and a few schools, so
placement *n* re-scans the ~*n* lots already filled: **O(placements × lots)**.

**Verdict: the cursor below is the right cure for this walk, but the walk was not where the time
went.** The `frontageLots` pre-filter that made `TryChooseAnchor` cheap (the 344 s → 5 s note in
`WorldMap`) never applies to the expensive path at all: `TryPlaceNear` asks `CanPlace` about a
*tile*, not about a lot, so the frontage set is never consulted. What the walk did do on every call
was ask `WorldMap.FindLot` — and that lookup, not the walk, was the hotspot.

### 2. `DirectHire` copies the whole worker list once per posting — real, and small

`PopulationGenerator.DirectHire` (`:386`) runs `foreach (var worker in workers.ToList())` inside
`foreach (var postingEntity in postings)`, and calls `workers.Remove(worker)` (an O(n) scan) for
every hire. With ~1 700 workers and ~120 postings that is ~200 000 list copies plus quadratic
removals: **O(postings × workers)** with an allocation per posting.

**Verdict: exactly as described, and 2 ms of the 870 509 ms baseline — not the hotspot.** It was
fixed anyway because it is the plan's change, not because the clock asked for it.

### 3. `EnsureCompanies` queries the whole world per company — right about the place, wrong about the cost

`PopulationGenerator.cs:660` runs a `world.Query(Office, NetworkId)` for every company just to find
the office the repository has *just created*: **O(companies × offices)** plus a full world scan each
time.

**Verdict: `EnsureCompanies` is where essentially all the time went (869 059 ms of 870 509 ms), but
not because of this query.** One `FindLot` per candidate tile of an office's ring search did it. The
per-company scan was paid too and is gone (change 3 below); it was never the term.

### 4. Suspect, not proven: `TryPlaceNear` — it was the answer

`CompanyRepository.Add` sites each office with `TryPlaceNear`
(`BuildingPlacementService.cs:83`), which walks rings of candidate tiles and calls `CanPlace` on
each. Its radius is fixed, so it is bounded, but it runs per company and had to be measured before
it was dismissed.

**Verdict: not dismissed — it is the answer.** Once the lot lookup inside it became O(log lots),
the ring search's own work is what remains of `EnsureCompanies` (see *Still slow, measured*).

## What was actually slow

`WorldMap.FindLot` was `lots.Values.Where(...).OrderBy(...).FirstOrDefault()`: a walk of every lot
in the world plus a sort, per call. `CanPlace` calls it whenever the caller has no lot in hand, and
`BuildingPlacementService.TryPlaceNear` (GLF-83 — offices sited within 64 tiles of a home anchor)
calls `CanPlace` **once per tile of the ring search**. At the product extent that is ~4.4e5 lots per
candidate tile: ~8 000 candidates × ~5 ms, per company.

## The fix — as designed, and as landed

The plan's three changes, plus one the measurement added. Each of the first three preserves the
exact iteration order, so the generated world for a given seed must stay byte-identical — that is
the acceptance, not "it feels faster". The fourth is a lookup organisation, not a rule change, for
the same reason.

### 1. A placement cursor per zone (`WorldMap`) — landed as designed

- Keep `int firstOpenIndex` per `MapZone` over the existing `lotsById` ordering.
- `TryChooseAnchor` starts at that index instead of 0.
- After a successful placement, advance the cursor past the lot that was used **only when that lot is
  now fully occupied** (every tile in `lot.Bounds` is in `occupiedBy`). If the lot still has free
  tiles, leave the cursor where it is: a smaller footprint could still fit there, and skipping it
  would change the world.
- On `Remove` / `ReleaseLot` (demolition, relocation), reset the zone's cursor to the minimum of its
  current value and the released lot's index — the only case where an earlier lot can become viable
  again.
- Exactness argument: the cursor only skips lots that cannot accept ANY footprint, so the first
  viable lot found is the same one the from-zero walk would find.

**Landed** as `perf(map): a placement cursor per zone`, with one case the plan did not foresee: the
cursor is forgotten entirely when a placement restored from a snapshot cannot name its lot —
conservative in the safe direction.

### 2. One pass over seats, one queue of workers (`DirectHire`) — landed as designed

- Build `Dictionary<Entity, Queue<Entity>> seatsByPosting` in a single `world.Query(OpenPosition)`
  pass, preserving world order within each posting.
- Replace `workers.ToList()` + `workers.Remove` with a `Queue<Entity>` of workers, filled once in
  list order. For each posting (in the existing posting order): dequeue workers until the posting's
  seats or the hire budget run out; skip dead/already-employed workers by discarding them.
- Exactness argument: the current code always restarts the worker scan at the first un-hired worker
  and removes hires; a queue yields the same worker for the same posting. Discarding an
  already-employed worker is safe because nothing in this loop un-employs anyone.

**Landed** as `perf(population): one pass over the seats and one queue of workers`: posting order,
hiring order and the GLF-86 arrival reserve are unchanged. This phase was already 2 ms; it is here
because it is the plan's change, not because the clock asked for it.

### 3. Use the office the repository just created (`EnsureCompanies`) — landed as designed

- Have `CompanyRepository.Add` return the office entity (it already creates it), and use that instead
  of the per-company `world.Query(Office, NetworkId)` at `:660`.
- If changing the repository's signature is undesirable, the fallback was to collect offices into a
  dictionary once before the loop — the point is one pass, not N.

**Landed** as `perf(population): EnsureCompanies takes the office Add just created`:
`CompanyRepository.Add` gained an `out Entity office` overload (the old signature delegates to it),
so the signature change was taken and the dictionary fallback was not needed.

### 4. Find the lot containing a rectangle by column index, not by scanning — the change the measurement added

Nothing in the plan proposed this; the clock did. **Landed** as
`perf(map): find the lot containing a rectangle by column index, not by scanning`. Lots do not
overlap, so the containing lot is one answer: two binary searches (the column whose `MinX` is the
greatest at or below the rectangle's, then the row in it by `MinY`), indexed once in `Load`. It is
used only when the layout is one uniform lattice; any other layout keeps the old scan, so legacy and
synthetic maps are answered exactly as before.

### 5. Pin the result — landed as `test(worldgen): pin the generated population's world signature`

`PopulationGenerationGoldenTests`, described under the gate below.

## The probe (throwaway, never committed) and the targets it was meant to hit

A local test built the product world (`new SimulationEngine { MapOptions = MapOptions.Default,
RandomSeed = 1 }.Initialize()`), timed `GeneratePopulation(n, seed: 1)`, wrapped each generator
phase in a `Stopwatch`, and dumped a canonical signature of the resulting world. Both halves are
throwaway; the signature survived as the permanent test below. The plan asked for this first and
again after, at 2 500 genoses and at 5 000 (the ceiling) in both cases.

Phase breakdown, 300 genoses, seed 1, before → after (ms):

| phase | before | after |
|---|---|---|
| EnsureSchools | 88 | 87 |
| EnsureHousing | 102 | 94 |
| **EnsureCompanies** | **869 059** | **130** |
| CreateGenos | 1 151 | 1 184 |
| BuildPairs (family pairing) | 26 | 27 |
| BuildHouseholds | 60 | 40 |
| DirectHire | 2 | 2 |
| IndexRebuild | 8 | 7 |
| BootstrapUtilities | 8 | 9 |
| HousingReserve | 1 | 1 |
| **total** | **870 509** | **1 583** |

At 2 500 genoses, after: `EnsureCompanies` 764 ms, `CreateGenos` 1 503 ms, `BuildHouseholds`
1 204 ms, `BuildPairs` 411 ms, everything else < 130 ms — 4 124 ms total.

**The plan's targets, against that:** generation under ~20 s at 2 500 on this machine — met, at
4 124 ms. Scaling closer to linear than quadratic between 2 500 and 5 000 — unmeasured: the record
has 300 and 2 500, and no 5 000-generation number was captured, so the "quadrupling the population
must not multiply the time by more than ~8" ceiling has no second point to test against.

## The acceptance gate: the world is identical, not merely similar

This was the plan's determinism guard, stated before any change: capture a snapshot of a freshly
generated world (2 500 genoses, seed 1) before the change and after it, and compare — genos count,
every genos' network id, household/unit assignment, employment assignment, building placements. The
world must be identical, not merely similar. `MapGenerationGoldenTests` pins the *map*; the
population needed its own comparison, because the *order* in which genoses are dealt households,
units and seats is part of what the seed means.

The probe dumped one canonical line per observable — every building placement (network id, kind,
anchor, footprint, entry, rotation), every genos (network id, name, age, cash, lifecycle stage,
household, role, unit, tile, aptitude), every employment record, job seeker, pension and retirement
income, every household, housing unit, arrival-reserve marker, company, office, posting, seat and
school, and the relationship edges — sorted ordinally so dictionary/archetype iteration order cannot
leak in, then hashed.

At **300 genoses, seed 1, product extent**:

- pre-change dump: 1 517 lines, SHA-256 `7ED5AF78FCA12B09C84CCF7C3867795BFEB2EE03457718E37CF7A5EEFEBAEEA1`
- post-change dump: 1 517 lines, **the same digest**; `diff` of the two files is empty
- relationship edges: 372 lines, `2B1A672CE41128B4232BAEA4EE24FE20396EAD0F4ECCCD139B773BDB565C6625`, unchanged

That digest was re-derived from the *pre-change* dump in the culture-free format the permanent test
uses (money as integer cents, floats as shortest round-trip, booleans as 1/0, absent optional
components omitted) and lands exactly on the value the test pins:
`A56F3C4C7ACAE0492EE15904DC38E1E056F3585FB54AA26BE1A1644959C89E80` (1 082 lines). So the pinned
value is the world `develop` generated before the optimisation, not a value captured afterwards.

At 2 500 genoses the post-change world hashes to
`3FFB008A1C67836873A9912BA671B29649599747D219CC0D937E620DFC1B783B` (12 606 lines,
3 042 relationship edges) — the pre-change run at that size never finished, so there is no second
number to compare it against; the identity evidence is the 300-genos pair plus the fact that each
change is a lookup reorganisation, not a rule change.

## Still slow, measured

After the four changes, at 2 500 genoses (4 124 ms total):

- `CreateGenos` 1 503 ms — genos creation, traits, ledger entries, map spawn placement.
- `BuildHouseholds` 1 204 ms — one household per adult plus `HousingAllocator.TryAssignBest`.
- `EnsureCompanies` 764 ms — now dominated by `TryPlaceNear`'s ring search itself: ~8 000
  `CanPlace` calls per company, each reading a footprint's tiles and its road perimeter. The lot
  lookup inside it is now O(log lots), so what is left is the ring search's own work. Siting
  offices without a 64-tile spiral (index the frontage lots and query them by distance, or search
  lot-by-lot instead of tile-by-tile) is the next win if this phase matters again.
- `BuildPairs` 411 ms — family pairing.
- Map generation itself is 20 s and is untouched by this card; it is now the largest single term of
  a cold world create.

## The defect this measurement found (not fixed here)

At the product extent, **no company can be sited at all**, so a freshly generated town has no
employers: `companies = 0`, `postings = 0`, `seats = 0`, `employed = 0` (300 genoses, seed 1; the
same at 2 500 — see the pinned dump). Every `TryPlaceNear` for an office exhausts its 64-tile
search and `EnsureCompanies` skips the company (its health-check event says
"`N` could not be sited and were skipped"). The pipeline road network is settlement-confined, so the
lots near a home anchor that are not already built on have no road frontage for an office.

That is a GLF-83 siting defect, not a performance one, and fixing it would change the world — so it
is out of scope here, still unfixed, and must not be "fixed" by an optimisation. It is filed as
`docs/tickets/0001-a-fresh-town-has-no-jobs.md`. `PopulationGenerationGoldenTests` pins the zero
explicitly so that whoever fixes siting re-pins the world deliberately.

## Out of scope (from the plan, not taken up here)

- Making `POST /api/simulation/start` asynchronous (202 + progress endpoint). The plan kept the
  synchronous contract and made the work fast enough for the contract to be usable; the asynchronous
  shape is a separate ticket if it is wanted.
- The client's behaviour while a world is being created (it shows the loading state and does not
  retry the manifest). Worth a follow-up now that start is fast.

## Risks — as the plan wrote them, settled by the measurement

- **The cursor is the only change that could alter the world if its "fully occupied" test is wrong.**
  It was the one thing to get right, and it is covered: the pinned digest above is the gate, and the
  300-genos world came through it byte-identical.
- **"`TryPlaceNear` may still dominate after these fixes."** Measured: it is 764 ms of the remaining
  4 124 ms — the ring search itself, real and bounded, and not the hotspot any more. Measured before
  adding a fourth change, as the plan required; the fourth change went at the lookup instead.
