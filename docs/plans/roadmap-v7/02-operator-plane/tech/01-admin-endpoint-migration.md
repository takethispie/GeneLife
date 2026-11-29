# Admin Endpoint Migration

## Context

V6's record: the legacy admin endpoints wait up to 50 ms for the next tick before responding. The newer admin endpoints already return `202 Accepted` with a command id, so the codebase contains two answers to the same question and the operator plane's behaviour depends on which endpoint an operator happens to call.

V6 also notes a related fix: legacy admin mutations now go through typed admin commands. This step closes the remaining half — the response shape and the blocking wait.

## Design

1. **Inventory first.** The record does not enumerate the blocking endpoints. Find them by the wait itself rather than by guessing from route names: locate the code path that waits for the next tick, then list every endpoint that reaches it. The deliverable of this half is a table of endpoint -> command -> owner, agreed before any code moves.
2. **Migrate mechanically.** For each endpoint, drop the wait and return `202 Accepted` plus the command id, following the newer endpoints exactly. The command surface already exists, so no new command types are expected; if one is needed, that is a signal the inventory was incomplete.
3. **Decide, do not drift, on the exceptions.** Any endpoint that genuinely must answer synchronously — a read-back an operator UI depends on, or a decision the next tick needs — gets a recorded reason and stays. The failure mode to avoid is leaving the rest unmigrated by omission.
4. **Do not touch the simulation path.** Commands are still drained at tick start under the write lock. Only the HTTP response changes.

## Tasks

- [x] Locate the wait-for-next-tick path and enumerate every endpoint that reaches it.
- [x] Record the endpoint -> command mapping, including any endpoint with no typed command yet.
- [x] Migrate the endpoints to `202 Accepted` + command id, matching the newer pattern.
- [x] For each endpoint left synchronous, record the reason.
- [x] Confirm no admin endpoint waits on the tick after the change, and that the command is still applied exactly once.

## Files

- `Genelife.API/Endpoints/` (legacy admin endpoints and their Wolverine counterparts)
- `Genelife.Application/Commands/AdminCommand.cs`
- `Genelife.Application/Services/SimulationEngine.cs` (command application only)

## Contracts

- Response shape becomes `202 Accepted` + command id for migrated endpoints.
- Commands remain applied at tick start, exactly once, under the write lock.
- No simulation behaviour changes.

## Acceptance

- No admin endpoint blocks waiting for the next tick, except those with a recorded reason.
- The endpoint -> command inventory exists and matches the code.
- A migrated endpoint returns a command id that can be used to observe the outcome.

## Result

Delivered. The endpoint -> command -> owner inventory is recorded in
[`01-admin-endpoint-inventory.md`](01-admin-endpoint-inventory.md) (produced before any code
moved). The wait-for-next-tick path was located at `SimulationEngine.ExecuteAdminCommandSync`
(completing `adminWaiters` from `DrainAdminCommands` at tick start); five HTTP endpoints reach
it and all five now return the newer shape. The four `Genelife.API/Handlers/*` message
counterparts on the same path were migrated too, so no code in the API assembly calls the
blocking manager methods any more. `DELETE /api/companies/{networkId}` and the
lifecycle/map-control endpoints stay synchronous with recorded reasons (see the inventory).
No simulation-path code changed: commands are still enqueued via
`SimulationEngine.EnqueueAdminCommand` and applied exactly once at tick start under the write
lock.

Tests: `Genelife.Api.IntegrationTests` 97/97 green (endpoint shape, `Location` header,
observable `/api/commands/{id}` outcome, exactly-once), `Genelife.Domain.Tests` 717/717 green
(the sync-manager contract in `AdminCommandQueueTests` is unchanged).
