# Admin Endpoint Inventory (recorded before any code moved)

Companion record for [`01-admin-endpoint-migration.md`](01-admin-endpoint-migration.md).
Produced by inspecting the wait itself (the step doc's rule: "find them by the wait
itself rather than by guessing from route names"), not by enumerating route names.

## The wait-for-next-tick path

The one code path that *waits for the next simulation tick* is:

- `SimulationEngine.ExecuteAdminCommandSync(AdminCommand, TimeSpan?)`
  (`Genelife.Application/Services/SimulationEngine.cs`) — allocates a
  `TaskCompletionSource<CommandResult>` into `adminWaiters`, enqueues the command and
  blocks the request thread on `waiter.Task.Wait(...)`.
- The waiter is completed by `SimulationEngine.DrainAdminCommands()`, which runs at the
  start of `SimulationEngine.Tick` (`DrainAdminCommands()` is called at the top of
  `Tick`), and applies each command under the world write lock.

Its only caller is `SimulationManager.ExecuteAdminSync(...)`, reached by exactly four
manager methods: `AddGenos`, `AddCompany`, `DeleteGenos`, `SetGenosAction`. Those four
are the blocking admin mutations the V6 record named
(`docs/plans/roadmap-v6/IMPLEMENTATION.md`, item 3.1).

No other wait-for-next-tick mechanism exists: the only other `TaskCompletionSource` /
timed wait in the API is `SnapshotBroadcastService`'s broadcast timer, which is not on a
request thread.

## Endpoint → command → owner (the blocking set)

Every HTTP endpoint that reaches `ExecuteAdminCommandSync`, and the typed command it
enqueues. "Owner" = the component that applies the command, on the tick.

| # | Endpoint | Method | File | Typed command | Reaches the wait via | Owner |
|---|----------|--------|------|---------------|----------------------|-------|
| 1 | `/api/genoses` | POST | `GenosEndpoints.CreateGenos` | `CreateGenosCommand` | `SimulationManager.AddGenos` | `SimulationEngine.DrainAdminCommands` (tick, write lock) |
| 2 | `/api/genoses/{networkId}/action` | POST | `GenosEndpoints.SetGenosAction` | `SetGenosActionCommand` | `SimulationManager.SetGenosAction` | same |
| 3 | `/api/genoses/{networkId}` | DELETE | `GenosEndpoints.DeleteGenos` | `DeleteGenosCommand` | `SimulationManager.DeleteGenos` | same |
| 4 | `/api/companies` | POST | `CompanyEndpoints.CreateCompany` | `CreateCompanyCommand` | `SimulationManager.AddCompany` | same |
| 5 | `/api/simulation/genoses` | POST | `SimulationEndpoints.AddGenos` | `CreateGenosCommand` | `SimulationManager.AddGenos` | same |

No new command type is required: all five already have a typed `AdminCommand`. The
command surface is complete.

### Wolverine message handlers on the same path

`Genelife.API/Handlers/*.cs` are the Wolverine message counterparts of four of the
endpoints above and call the identical blocking manager methods. They are not HTTP
endpoints (no route), but they reach the same wait, so they are migrated too.

| Handler | Typed command | Reaches the wait via |
|---------|---------------|----------------------|
| `CreateGenosHandler.Handle` | `CreateGenosCommand` | `SimulationManager.AddGenos` |
| `CreateCompanyHandler.Handle` | `CreateCompanyCommand` | `SimulationManager.AddCompany` |
| `DeleteGenosHandler.Handle` | `DeleteGenosCommand` | `SimulationManager.DeleteGenos` |
| `SetGenosActionHandler.Handle` | `SetGenosActionCommand` | `SimulationManager.SetGenosAction` |

## Endpoints deliberately left synchronous (recorded reasons)

These are admin mutations that are **not** on the wait-for-next-tick path. The step doc's
rule is "any endpoint that genuinely must answer synchronously … gets a recorded reason".

| Endpoint | Method | File | Why it stays synchronous |
|----------|--------|------|--------------------------|
| `/api/companies/{networkId}` | DELETE | `CompanyEndpoints.DeleteCompany` | Does **not** wait for the next tick. It calls `SimulationEngine.ExecuteWithWorld` — a lock-guarded in-place mutation on the request thread, not a `TaskCompletionSource` wait. It is not one of the four V6 blocking mutations, and it has no typed `AdminCommand`; migrating it would require inventing `DeleteCompanyCommand`, which the step doc flags as an inventory-completeness signal rather than a licence to add one. Left synchronous, unchanged. |
| `/api/simulation/{start,stop,save,restore}` | POST | `SimulationEndpoints` | Lifecycle/control operations, not world mutations. They do not enqueue an admin command and never wait for the next tick. Unchanged. |
| `/api/map/create` | POST | `MapEndpoints.CreateMap` | Asynchronous long-running world generation initiated by the operator; it never waits on the tick. Unchanged. |

## Migrated response contract

For every row in the blocking set, the new response is the existing in-repo shape used by
the newer endpoints:

```
202 Accepted
Location: /api/commands/{commandId}
{ "commandId": "<guid>" }
```

Outcomes are observed with `GET /api/commands/{commandId}`
(`EconomyEndpoints.GetCommand`, backed by `SimulationEngine.GetCommandResult`), which is
already registered.

Simulation behaviour is unchanged: the command is still enqueued via
`SimulationEngine.EnqueueAdminCommand` and drained at tick start under the write lock,
applied exactly once (deduplicated by command id through `seenAdminCommands`).
