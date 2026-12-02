# GeneLife

NPC population simulation

## V1 Status
- Economy, housing and life-stage systems are implemented.
- See [docs/plans/roadmap-v1/STATUS.md](docs/plans/roadmap-v1/STATUS.md) for verification and known limitations.

## Clients
- **Game client: Godot** (`GeneLife.Desktop`, separate repo) - Godot 4.7 mono, drawn from the
  server's published world over HTTP + JSON.
- **Operator surface: `Genelife.Web`** - the Blazor observatory (data, economy, housing,
  lifecycle, map inspector). Not a game client.
- The **PixiJS browser game client** (`clients/browser`) was decommissioned 2026-12-03. Its
  admin Playwright harness survives as `clients/admin-e2e`. History: see
  [docs/plans/roadmap-v3/STATUS.md](docs/plans/roadmap-v3/STATUS.md).

Run the whole stack (PostgreSQL, API and the web observatory) with Aspire:

```bash
dotnet run --project GeneLife.AppHost
```

The AppHost launches the API and the `Genelife.Web` observatory on
`http://localhost:5068`.

## V4 & V5 Status
- V4 traits, relationships, attraction, reproduction and inheritance, and V5 appearance, consumption/utilities, social and live-operations features are implemented.
- See [Roadmap V4](docs/plans/roadmap-v4/README.md), [Roadmap V5](docs/plans/roadmap-v5/README.md) and their `STATUS.md` files for evidence and open follow-ups.

## Active Roadmap
- [V6 — Tick Performance](docs/plans/roadmap-v6/README.md): reduce dropped ticks at 2,000 genoses under 32-player load.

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
