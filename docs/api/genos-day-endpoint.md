# `GET /api/genos/{networkId}/day` — one genos' action timeline

**Status:** implemented. **Scope:** the data source for the day ribbon's single timeline — what the
selected genos did today and what he is doing now. Empty elsewhere: the strip draws nothing that is
not in this payload.

## The endpoint

```
GET /api/genos/{networkId}/day
  -> 200 { "networkId": <ulong>,
           "asOfTick": <long>, "dayStartTick": <long>, "ticksPerDay": <int>,
           "current": { "actionType": <string>, "startTick": <long>, "expectedEndTick": <long> } | null,
           "entries": [ { "actionType": <string>, "startTick": <long>, "endTick": <long> }, ... ] }
  -> 404 { "message": "Genos not found" }   (no running world, or the id is not in it)
```

- **All values are TICKS.** The client converts with `ticksPerDay`; there is no wall-clock field and
  no server-side formatting of the day.
- **`entries` are CLOSED actions only**, sorted by `startTick`, for the current day
  (`startTick >= dayStartTick`). A span in flight is never in `entries`, so the timeline can never
  draw ahead of the present.
- **`current`** is the span in flight, or `null`. `expectedEndTick` is `startTick + duration`; it
  equals `startTick` for an action that declares no duration (a work shift carries none) — the span
  is then ended at the tick the action really changes, never inflated.
- **An empty day is reachable and is the honest answer:** `entries: []` with `current: null`. No span
  is invented to fill the strip.
- **`asOfTick`** is the freshness stamp: a payload whose `asOfTick` did not advance is stale, and the
  client should re-request rather than render a plausible zero.

## Action vocabulary

Lowercase, one value per `ActionType`, stable enough to colour and key a legend on:

`idle` · `sleep` · `shower` · `eat` · `toilet` · `work` · `study`

`idle` never appears as an entry or as `current`: doing nothing is empty ground on the strip.

## Where the spans come from

The ledger is a **read model, in process memory** (`GenosActionLedgerStore`, next to
`ScheduleEventLog`), fed by `ActionLedgerSystem` (order 250) observing the `CurrentAction`
transition each tick. It holds one day of data per genos and is dropped on world reset/shutdown.

It is deliberately not persisted and not a Marten projection document: `GenosDocument` is
event-driven and carries no simulation tick, and giving `GenosActionStarted` a producer would append
a per-genos row to `mt_events` on every action change — the regression that removed
`GenosNeedsChanged` (t_e2564c46). Observing between `DecisionSystem` (200) and `ActionSystem` (300)
also keeps the recorded duration exact: `TimeRemaining` has not been decremented yet.

## Behaviour you can rely on

- A span with a declared duration ends at `startTick + duration` even if no completion ever arrives
  (a stuck action cannot stretch for ever).
- A span is also closed when the next action starts (an interrupted action ends where the next
  begins).
- At a day rollover the previous day's spans are pruned, `dayStartTick` advances, and the strip
  starts empty and refills. A span still in flight across the boundary stays `current` with its
  original `startTick`; the client may clamp it to the day.
- **The ledger survives no restart.** A restored world starts with empty ledgers: the payload says
  "nothing recorded", not "nothing happened".

## Getting a valid network id

`GET /api/genoses` is served from the Marten read model and can still hold the **previous** world's
ids for a few seconds after a restart; those ids 404 here. Take the id from
`GET /api/genoses/positions` or the live snapshot instead.

## Verification

Live world, 2500 genoses, API tick rate 20/s (`ticksPerDay` 9600):

| `asOfTick` | observed |
|---|---|
| 624 | 5 work spans `101..176, 201..276, 301..376, …`; `current` = `work 601..601` |
| 5534 | 20+ spans, including `sleep 1076..1236` (160 ticks = 8 s) and `eat` at its 100-tick duration |
| 10195 | `dayStartTick` advanced `0 -> 9600`; entries reset (only `startTick >= 9600` remain); `current` = `shower 10176..10236` |

An idle genos returns `entries: []`, `current: null`.
