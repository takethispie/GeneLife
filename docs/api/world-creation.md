# World creation — a world is its map AND its people

**Status:** implemented (t_2f5f2dff). This reverses the earlier resolution of
`t_2b5e32dd`/PR #179, on the PO's ruling: *"I want it auto populated, world creation
should include creating its content not just the map."*

## The contract

- **`POST /api/simulation/start` creates the world's content.** It builds the map and
  then creates the population on it. It never refuses a world for having no population.
  (#179 answered the same question the other way and returned
  `409 { code = "no_population" }`; that refusal is gone.)
- **Response:** `200 { message, population, tick }` — `population` is the content the
  start just created, `tick` is the world's **age zero (0)**: creating people is
  content, not elapsed time (t_24c319ad). The live tick advances from there as the loop
  runs, so read `tick` from the creation, not from a later poll.
- **One population rule for both creation paths** — `WorldPopulation.Resolve(int? requested)`
  in `Genelife.Contracts/Dtos/MapCreation.cs`:
  - an explicit count (`POST /api/map/create { population }`) is honoured as given,
    capped at `WorldPopulation.Maximum` (5,000); an explicit **0** is an admin asking
    for an empty world;
  - an **absent** count (start has no body) resolves to `WorldPopulation.Default`
    (**2,500** — the ruled default world population; **amended 2026-11-30**, lowered from
    5,000 on the PO's instruction *"lower population from 5000 to 2500"*).
- **The world a start creates is the engine's configured spec.** The API host
  configures `MapOptions.Default` (now **16,000×16,000**;
  `Genelife.Domain/Map/MapOptions.cs`) rather than the
  engine's 256×256 pre-creation scaffold: the scaffold cannot house the default
  population — ~411 buildings against ~400 lots (GDD 3.3) — and measured, company
  headquarters placement **fails** at 2,000 genoses on the scaffold and **succeeds** on
  the default extent. A spec chosen by `POST /api/map/create` replaces it for the life
  of the world it creates (stop → start rebuilds *that* world).

## Measured cost of creating the content (Release, this machine)

*(Measured at the then-default extent and 5,000 genoses; the product default is now 16,000×16,000 and 2,500 — see the note above.)*

| | scaffold 256² | default extent |
|---|---:|---:|
| map generation | 3.6 ms | 717 ms |
| 5,000 genoses | 3,073 ms | 3,101 ms |
| company HQ after | **fails** at ≥2,000 genoses | placed |

- The generation runs under the engine's write lock, so one tick overruns its 50 ms
  budget by ≈3.7 s; the loop then drops the catch-up backlog. It is a **one-off at
  creation**, not per tick.
- Events queued by generating 5,000 genoses: **≈19,100** (one-off at creation). This is
  not the per-tick event spam PR #180 removed (`genos_needs_changed`), but it is the
  reason a world creation is visible in `mt_events`.

## The hazard #179 identified, kept loud

A world with a map and no people *looks healthy and is not* (t_2b5e32dd). The signal is
now a **warning log and a metric**, never an HTTP status:

- log line `EMPTY WORLD (<context>): a world with a map and NO POPULATION is being
  served …` from `SimulationManager.WarnIfNoPopulation`;
- counter `emptyPopulationWarnings` and text `emptyPopulationWarning` on
  `GET /api/simulation/status` and `GET /api/simulation/metrics`.

It fires when a world is created with an explicit population of 0
(`POST /api/map/create { population: 0 }`) and when a world is **loaded** without people
(boot restore, `POST /api/simulation/restore`).

## Boot (`SimulationManager.StartAsync`)

Boot does **not** populate. Populating is the explicit act of starting or creating a
world, and auto-populating on boot would silently invent people into a saved world and
resurrect one that legitimately went extinct. So a restored world with a map and no
people is served — **loudly** (see above), never silently and never refused.

## Tests

- `Genelife.Domain.Tests/Services/SimulationStartTests.cs` — the resolution rule only
  (`WorldPopulation.Resolve`); the start paths themselves stand up a world, so they are
  asserted in the integration suite below, not in the unit project.
- `Genelife.Api.IntegrationTests/Endpoints/Wolverine/SimulationStartPopulatesWorldTests.cs`
  — start on a fresh store yields a populated world (observed: `WorldPopulation.Default`
  genoses — **2,500** today), tick 0,
  no empty-population warning.
- `Genelife.Api.IntegrationTests/Endpoints/Wolverine/EmptyPopulationSignalTests.cs` — an
  explicitly empty world is served loudly, never refused; stop → start recreates the content.

The integration suite connects through the **compose store** (`genelife_dev` on localhost:5432, the
same base `ConnectionStrings:Postgres` the standalone API uses — see README "Data stores: two
Postgres instances") but never writes to `genelife_dev` itself (t_e2564c46): its default is a
temporary `genelife_test_<guid>` database, created per run and dropped on exit, with
`GENELIFE_TEST_POSTGRES` used verbatim when set and `GENELIFE_TEST_PERSIST_DB=1` opting into the
persistent `genelife_dev_test` database (`Genelife.TestSupport/TestDatabase.cs`).
