# GeneLife

NPC population simulation

## Roadmap
- **[docs/plans/ROADMAP.md](docs/plans/ROADMAP.md)** — the roadmap, V1: one document, no versions.
  It records where the game is, the live V8 desktop-client milestone, and the open work.
- The work itself lives in [docs/tickets/](docs/tickets/); the roadmap is direction, not work.

## Clients
- **Game client: Godot** (`GeneLife.Desktop`, separate repo) - Godot 4.7 mono, drawn from the
  server's published world over HTTP + JSON.
- **Operator surface: `Genelife.Web`** - the Blazor observatory (data, economy, housing,
  lifecycle, map inspector). Not a game client.
- The **PixiJS browser game client** (`clients/browser`) was decommissioned 2026-12-03. Its
  admin Playwright harness survives as `clients/admin-e2e`. History: see the V3 row of
  [docs/plans/ROADMAP.md](docs/plans/ROADMAP.md) and git history at `5984fb3`.

Run the whole stack (PostgreSQL, API and the web observatory) with Aspire:

```bash
dotnet run --project GeneLife.AppHost
```

The AppHost launches the API and the `Genelife.Web` observatory on
`http://localhost:5068`.

## Data stores: two Postgres instances

GeneLife has **two** PostgreSQL 18 stores. They are not interchangeable, and only the first one
holds the dev world. Read this table before pointing anything at a database.

| Store | Who runs it | Database | How the API finds it | Holds |
| --- | --- | --- | --- | --- |
| **AppHost store** | `dotnet run --project GeneLife.AppHost` — Aspire starts the container (`GeneLife.AppHost/Program.cs`: `AddPostgres("postgres").WithDataVolume()`) with the volume `genelife.apphost-<hash>-postgres-data` | `genelife` | Aspire injects the `genelife` connection string at launch | **the dev world** — every world, event and plane row an AppHost run creates |
| **Compose store** | `docker compose up -d postgres` — `docker-compose.yml`, container `genelife-postgres`, named volume `genelife_genelife-postgres-data`, port `5432` | `genelife_dev` | `ConnectionStrings:Postgres` in `Genelife.API/appsettings.json` and `appsettings.Development.json` | the standalone store: the API run **without** the AppHost, and the base database the integration suite connects to |

The compose service exists only so the API can run standalone and so the test suite has a server;
it is not a shortcut into the dev world. In detail:

- `dotnet run --project Genelife.API` (the `http` profile sets `ASPNETCORE_ENVIRONMENT=Development`)
  connects to `genelife_dev` on `localhost:5432`, i.e. the compose store. That is a **different
  store**: it will not show the world the AppHost run created, and while it is empty it answers
  "no world". Marten provisions its schema there on first use.
- The AppHost run never touches `genelife_dev`, and `docker compose` never touches the AppHost
  volume. An AppHost run's data lives and dies with its Aspire volume, not with the compose file.
- Both appsettings files name the same database (`genelife_dev`) on purpose, so the standalone path
  works out of the box against the compose container. The AppHost path cannot be misdirected by an
  appsettings value: Aspire overrides the connection string with the `genelife` one at launch.
- The compose service now has a named volume. Before that, recreating the container started a fresh
  empty cluster — which is exactly how the development connection string came to point at a store
  with no tables in it.

Start a **new world from an empty store** — the world reset. It drops and re-provisions every
world document, every event and every table of the store (`snapshots`, `map_planes`), so nothing of
the previous world can be loaded or appended to again:

```bash
dotnet run --project Genelife.API -- --reset-world-store
```

It runs and exits without starting the API, which is why it works when a load refusal stops the
boot. With the API running, the admin "create world" (`POST /api/map/create` with `confirm: true`)
is the same reset followed by the new world. A load that cannot produce a component, a plane that
cannot be verified or a save at another schema **only refuses** — it never resets anything. See
`docs/plans/event-sourced-world-state.md` §5.1.

## Status
- V1–V6 are implemented and V5 is released; V7's balance spine is in band while its
  operator-plane and persistence tracks are open. The V8 desktop-client milestone is reached and
  gated. See [docs/plans/ROADMAP.md](docs/plans/ROADMAP.md) for the compressed record.

## Implemented Feature
- Very basic human eat-shower-sleep cycle
- work simulation with companies, job posting and application, revenue and hiring
  based on productivity
- Grocery store with catalog, stock, pricing and nutrition
- houses, store, offices building
- full NPC lifecycle: education, work, retirement, health, mortality, estates and population inflow
- player life: employment, housing, consumption, family actions, aging and death/respawn
- NPC and player relationships, attraction, reproduction and inheritance
- water and electricity networks, outages and household billing

## Testing

The suite is split by execution tier:

- `Genelife.Domain.Tests` — fast tests, no PostgreSQL or API host.
- `Genelife.Api.IntegrationTests` — API host, Marten and PostgreSQL.
- `Genelife.Performance.Tests` — load harness, performance guardrails and long-horizon scenarios.

Start PostgreSQL for the integration suite — this is the **compose store** (`genelife_dev`), not the
AppHost store; see [Data stores](#data-stores-two-postgres-instances):

```bash
docker compose up -d postgres
```

The suite never writes to `genelife_dev` itself: it creates a temporary `genelife_test_<guid>`
database per run and drops it on exit.

Run the fast suite:

```bash
dotnet build Genelife.Domain.Tests/Genelife.Domain.Tests.csproj
dotnet run --project Genelife.Domain.Tests/Genelife.Domain.Tests.csproj --no-build --no-launch-profile -- \
  -trait- "Category=Scenario"
```

Run the API integration suite:

```bash
dotnet build Genelife.Api.IntegrationTests/Genelife.Api.IntegrationTests.csproj
dotnet run --project Genelife.Api.IntegrationTests/Genelife.Api.IntegrationTests.csproj --no-build --no-launch-profile --
```

Run the performance and long-horizon suite:

```bash
dotnet build Genelife.Performance.Tests/Genelife.Performance.Tests.csproj
dotnet run --project Genelife.Performance.Tests/Genelife.Performance.Tests.csproj --no-build --no-launch-profile --
```

Tests use isolated Marten schemas and snapshot files, so repeated local runs do not share read-model state.

Observatory acceptance (the `admin-e2e` CI job):

```bash
cd clients/admin-e2e
npm ci
npm run check:admin-fixtures   # fixtures vs Genelife.Contracts DTOs
npm run test:e2e:admin         # Playwright against Genelife.Web
```
