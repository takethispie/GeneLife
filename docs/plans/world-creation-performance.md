# Cold world generation — measured, and what landed

**Status:** done on `perf/takethispie/cold-worldgen-hot-paths` (2026-12-05).
**Scope:** `PopulationGenerator.Generate` and the `WorldMap` lookups it drives — the seconds between
"create world" and a playable town, not the tick loop.

> **A note on this document.** The card pointed at this path as the plan. It did not exist in the
> repository — not on `develop`, `master`, any remote branch, or in the history of any of them
> (`git log --all -- docs/plans/world-creation-performance.md` is empty). The card text carried the
> three changes and their acceptance gate, and that is what was implemented; the numbers below are
> the ones actually measured here, not the ones a plan predicted. Where a plan figure is quoted it
> is marked as such.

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

## The probe (throwaway, never committed)

A local test built the product world (`new SimulationEngine { MapOptions = MapOptions.Default,
RandomSeed = 1 }.Initialize()`), timed `GeneratePopulation(n, seed: 1)`, wrapped each generator
phase in a `Stopwatch`, and dumped a canonical signature of the resulting world. Both halves are
throwaway; the signature survived as the permanent test below.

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

## What was actually slow

`WorldMap.FindLot` was `lots.Values.Where(...).OrderBy(...).FirstOrDefault()`: a walk of every lot
in the world plus a sort, per call. `CanPlace` calls it whenever the caller has no lot in hand, and
`BuildingPlacementService.TryPlaceNear` (GLF-83 — offices sited within 64 tiles of a home anchor)
calls `CanPlace` **once per tile of the ring search**. At the product extent that is ~4.4e5 lots per
candidate tile: ~8 000 candidates × ~5 ms, per company.

The `frontageLots` pre-filter that made `TryChooseAnchor` cheap (the 344 s → 5 s note in
`WorldMap`) does not help this path at all: `TryPlaceNear` asks `CanPlace` about a *tile*, not about
a lot, so the frontage set is never consulted.

## What landed — one commit per change

1. **`perf(map): a placement cursor per zone`** (`WorldMap`) — `int firstOpenIndex` per `MapZone`
   over the existing `lotsById` ordering; `TryChooseAnchor` starts there. The cursor advances past a
   lot only when **every** tile of it is occupied (a lot with one free tile can still take a smaller
   footprint, so skipping it would change the world), and rewinds on `Remove`/`ReleaseLot`
   (`min(current, releasedIndex)`), and is forgotten entirely when a placement restored from a
   snapshot cannot name its lot — conservative in the safe direction.
2. **`perf(population): one pass over the seats and one queue of workers`** (`DirectHire`) —
   `Dictionary<Entity, Queue<Entity>> seatsByPosting` from a single `world.Query(OpenPosition)`
   pass, in world order, instead of one full seat query per posting; and one `Queue<Entity>` of
   workers instead of `workers.ToList()` + `List.Remove` per posting. Posting order, hiring order
   and the GLF-86 arrival reserve are unchanged. This phase was already 2 ms; it is here because it
   is the plan's change, not because the clock asked for it.
3. **`perf(population): EnsureCompanies takes the office Add just created`** — `CompanyRepository.Add`
   gained an `out Entity office` overload (the old signature delegates to it) so the generator no
   longer queries every office in the world once per company to recover the entity the repository
   had just created.
4. **`perf(map): find the lot containing a rectangle by column index, not by scanning`** — the
   measured hotspot above. Lots do not overlap, so the containing lot is one answer: two binary
   searches (the column whose `MinX` is the greatest at or below the rectangle's, then the row in it
   by `MinY`), indexed once in `Load`. Used only when the layout is one uniform lattice; any other
   layout keeps the old scan, so legacy and synthetic maps are answered exactly as before.
5. **`test(worldgen): pin the generated population's world signature`** — `PopulationGenerationGoldenTests`.

## The acceptance gate: the world is identical, not merely similar

`MapGenerationGoldenTests` pins the map. The population needs its own comparison, because the
*order* in which genoses are dealt households, units and seats is part of what the seed means.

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
is out of scope here and must not be "fixed" by an optimisation. `PopulationGenerationGoldenTests`
pins the zero explicitly so that whoever fixes siting re-pins the world deliberately.
