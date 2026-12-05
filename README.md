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

Start PostgreSQL for the integration suite:

```bash
docker compose up -d postgres
```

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
