# Cadence Phase Staggering

## Context

Every monthly system (`RelationshipExposure`, `Conception`, `Birth`, `FamilyHousehold`,
`StateCare`, `Trust`, `Pregnancy`, `Rent`, `Health`, `HousingMove`, `ConsumerSpending`,
`UtilityOutage`, `UtilityConsumption`, `Attendance`, `Education`, `HousingModifier`, …)
fires on the same tick, as do the pay-cycle systems. That produces a periodic spike each
month — a thundering herd.

Measured with `PopulationScalingHarnessTests` at 5,000 genoses on the 32,000² product
world (20 Hz, snapshots inline, seed 20261129): the month-boundary tick averaged
**56–62 ms** against the 50 ms budget and the pay-cycle boundary **87 ms**, while every
other tick averaged ~5 ms. The **mean hid it** — a monthly pass is 1 tick in 100, so it
never moves p95 or the mean. That is why the earlier Release re-measurement (see
`IMPLEMENTATION.md`) read as "no gain": it was taken on `LoadHarness`, whose fixture
builds genoses without `NetworkId`/`Wallet`, so the heavy monthly systems never ran
there, and p95 cannot see a 1-in-100 spike anyway.

## Design (delivered)

`Cadence` gained an `Offset`, and `SystemRegistry` PHASE-SPREADS the periodic systems
(`spreadPeriodicCadence`, wired to `SimulationEngine.StaggerCadence`, ON by default):

- the periodic systems (cadence interval ≥ `TicksPerMonth`) are ordered by
  `ISimulationSystem.Order` and given a phase inside one shared window (20 ticks), so
  no single tick carries a whole month's (or pay cycle's) work;
- a system still receives the LOGICAL boundary tick (`context.Tick - offset`), so
  tick-derived work (RNG streams, due dates, event timestamps) is unchanged — only the
  physical tick it runs on moves;
- the phase is monotonic in `Order`, so every cross-class chain keeps its order: the
  monthly relationship exposure still precedes the pay-cycle attraction, and Payroll
  (500) still precedes ConsumerSpending (506) still precedes Rent (511) — the
  income-before-spend ordering the purchase gate depends on;
- a pass a MORE FREQUENT system consumes inside the same cycle is PINNED to the
  boundary (`Register(system, spread: false)`): `PlayerLifecycle` must inspect a dead
  genos before the every-tick `DeathProcessing` destroys it.

The harness records the schedule (`SimulationEngine.SystemCadence` → the report's
`periodicPasses`), so a spike is read off which pass lands on which tick instead of
being discovered from a trace.

## Tasks

- [x] Add an optional `Offset` to `Cadence`.
- [x] Assign offsets to the monthly and pay-cycle systems (the registry phase spread).
- [x] Confirm outcomes are unchanged (same number of runs per interval, different tick).
- [x] Run the 5k harness and record the per-tick p99 distribution.

## Files

- `Genelife.Application/Systems/ISimulationSystem.cs`
- `Genelife.Application/Systems/SystemRegistry.cs`
- `Genelife.Application/Services/SimulationEngine.cs`
- `Genelife.Performance.Tests/Performance/PopulationScalingHarnessTests.cs`

## Contracts

- Each system still runs once per interval.
- Only the tick on which it runs changes; the logical boundary tick is preserved.
- A system whose output a more frequent system reads in the same cycle stays on the
  boundary.
- A system registered before the spread is what `SystemRegistry.Schedule` reports.

## Acceptance

- [x] Monthly systems no longer all fire on the same tick.
- [x] The periodic overrun spike is gone from the month and pay-cycle boundaries
  (5k: 56–62 ms → 2–20 ms; production `SimulationLoop` overruns 3 → 0).
- [x] Balance and determinism tests pass; per-interval run counts are unchanged.
  The guarded decade case (`EconomyInvariantGuardrailTests.RentBurden_And_Gini_MeetV5Targets`,
  200 genoses seed 21) is green with the spread on, consistent with the band shift being
  bisected to the consumption ordering (`5ddc300`), not to staggering.
