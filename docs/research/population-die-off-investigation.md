# Population die-off: 5000 → ~255 genoses over ~107k ticks

**Status:** investigation, answered. **Author:** main-dev. **Date:** 2026-11-29.
**Card:** t_a8ceb6ea (`fix(sim): population collapses 5000 -> 256 over ~107k ticks`).

> **Do not tune balance to hide this.** This document states what the model does and why; it does
> not change the economy, mortality or reproduction numbers. Every fix below is a decision for the
> tech leader / product owner, not a silent retune.

## Answer in one line

The die-off is **not intended**, and there is **no equilibrium population** — the town decays
monotonically toward extinction. Births and immigration (the two continuity paths named by the GDD,
§4.5/§4.6) both stop, and the binding cause is a **population-wide health collapse that closes the
conception health gate** (`ReproductionOptions.MinimumConceptionHealth = 50`). Separately, the
growing `entities` count is a **JobApplication entity leak**.

## Method (measured, not inferred)

A throwaway console harness drives the production engine directly — no API, no PostgreSQL:

```csharp
var engine = new SimulationEngine(eventConsumerProbe: /* always-true probe */)
{
    MapOptions = MapOptions.Default,   // 32000 × 32000 product extent
    RandomSeed = 20261129,
    SnapshotsEnabled = false           // snapshots are orthogonal to population dynamics
};
engine.Initialize();
engine.GeneratePopulation(5000, 20261129);
for (var t = 1; t <= 100_000; t++) engine.Tick(1f / 20f);
```

The engine's outbound event channel is drained every tick so births / deaths / arrivals /
conceptions / pairings are counted from the real event stream, and `World.Archetypes` is dumped at
the report marks to attribute the entity growth. An always-true `IEventConsumerProbe` is required —
without a consumer the engine skips event collection entirely and the counters read zero.

- **Config:** population **5000** (production `GeneratePopulation`), 32000×32000, seed 20261129,
  snapshots off, 100 000 ticks = **83.3 simulated years** (1200 ticks/year).
- 100 000 ticks at population 5000 runs in ~2 min wall-clock.

## 1. Equilibrium population — there is none

| tick | sim years | living genoses | entities |
|---:|---:|---:|---:|
| 0 | 0.0 | 5000 | 20 046 |
| 10 000 | 8.3 | 4854 | 64 502 |
| 30 000 | 25.0 | 3119 | 223 044 |
| 50 000 | 41.7 | 1833 | 484 746 |
| 70 000 | 58.3 | 983 | 606 471 |
| 90 000 | 75.0 | 445 | 625 261 |
| 100 000 | 83.3 | **255** | 624 953 |

Cumulative over the run: **births 363, deaths 5267, immigrant arrivals 159, conceptions 440**
(net −4745). The curve is monotonic — 255 at 100k, 284 at 98k, still falling — and the survivors
are almost entirely elderly (`ages 65+ = 254`, `ages < 18 = 0`, `18–44 = 0`), so the trajectory is
extinction, not a plateau.

Reproduced the reported figure exactly: the long-running dev API saved **256** genoses at tick
107 750; this run reaches **255** at tick 100 000 on the same mechanism.

### Why there is no equilibrium

Vital rates are not "a bit low" — **replacement stops entirely**, and it stops around year 12–15:

| tick | cumulative births | cumulative conceptions | cumulative arrivals |
|---:|---:|---:|---:|
| 10 000 | 348 | 417 | 113 |
| 18 000 | 358 | 432 | 159 |
| 30 000 | 358 | 432 | 159 |
| 100 000 | 363 | 440 | 159 |

Deaths continue throughout (607 by year 8 to 5267 by year 83). The cause chain is:

1. **Population-wide health collapse.** `HealthSystem` drifts health monthly; the only positive term
   is `HealthPurchased` (`+1.5`), set by `ConsumerSpendingSystem` only from the *discretionary*
   pool left after food + hygiene + rent (`ConsumerSpendingSystem.cs`, "Health"/"Durable" buys).
   In this economy that pool is empty: measured `HealthPurchased` is set for **≤22 of ~5000** genoses
   in any month (0 for most of the run) while `FoodPurchased` is set for all. Measured average health:
   `94.1 @ t0 → 56.9 @ 3.3y → 41.0 @ 5y → 8.3 @ 10y → 1.1 @ 20y`. Health floors near 1–2 and never
   recovers.
2. **The conception gate closes.** `ConceptionSystem.Eligible` requires the carrying parent's health
   `≥ MinimumConceptionHealth (50)`. Measured eligible mothers (women 18–45, partnered, health ≥ 50):
   `719 @ t0 → 459 @ 5y → 28 @ 10y → 0 @ 15y`. Conceptions stop, so births stop.
3. **Immigration is stalled.** `PopulationInflowSystem` pauses when unemployment exceeds
   `UnemploymentPauseThreshold` (10%) and only admits arrivals when a housing vacancy exists.
   Arrivals freeze at 159 and never resume.
4. **Deaths keep running** (age risk past 65, `MaxAge = 110`, and health reaching 0). Nothing replaces them.

### Control experiment — the health gate is the binding constraint

Same world, same seed, 30 000 ticks, with **only** `ReproductionOptions.MinimumConceptionHealth = 0`
(diagnostic arm, not a shipped change):

| @ 30 000 ticks (25 y) | default | gate removed |
|---|---:|---:|
| living | 3119 | 3652 |
| cumulative births | 358 | 1016 |
| cumulative conceptions | 432 | 1540 |
| ages < 18 | 5 | 586 |

Removing the gate resumes births and keeps a child cohort alive. So the health gate *is* the binding
constraint on births, and the health collapse *is* what closes it.

**Nuance.** Even with the gate open the population still declines (deaths outrun births+immigration),
so the deeper driver is the economy/health dynamic itself, not only the gate. The gate is what turns a
gentle decline into a generation-ending cliff (children go to zero). Both halves matter; both are
economy/balance decisions and are deliberately left untouched here.

### Verdict on intent

Not intended. The GDD makes **births and immigration the continuity paths** (§4.5, §4.6) and its
vignettes assume a town that persists across decades (§11.2 "the population drifted", §11.4 "leave
the town running … after a decade"). A 95% die-off to a village of elderly is a defect, not a design
equilibrium.

## 2. The growing `entities` count — an unbounded JobApplication leak

`entities` grows while genoses shrink: 20 046 → 64 502 (10k) → 223 044 (30k) → 484 746 (50k) →
**~625 000** (tick ~90k, then it plateaus only because the population it depends on dies out).

Archetype attribution (tick 100 000):

| entities | component signature |
|---:|---|
| **614 545** | **`JobApplication`** |
| 3 939 | `HousingUnit + NetworkId` |
| 1 946 | `StoreInventory + StoreStockLink` |
| 1 447 | `OpenPosition` |
| 1 086 | `BuildingServiceLink + ServiceLinkOwner` |

**98.3 % of all entities at 100k are `JobApplication`** (it was already 40 225 of 64 502 at tick 10k,
62 %). Everything else is roughly static infrastructure.

**Cause.** `HiringSystem` (cadence 25) creates a new `JobApplication` entity for every
looking-for-work genos that has no *pending* application (`HiringSystem.cs` `DecideApplications` →
`world.Create(application)`). When an application resolves it is only marked
`Accepted`/`Rejected` (`HiringSystem.Accept`/`Reject`) — the entity is **never destroyed** — so the
still-unemployed genos is immediately free to apply again next pass and a fresh entity is created.
One persistent job seeker therefore emits one new entity every 25 ticks forever.

**Bounded?** No — it is unbounded by design in any world that has job seekers. It only *appears*
bounded here because the population itself reaches zero. Growth is roughly linear in
`(job seekers × ticks)`. It is also currently **free of any retention policy** (unlike
`LifeContext.MortalityLog`, which caps at 2 000).

**Why it is not a one-line fix.** Two pieces of intent are pinned to keeping resolved applications:
the test `HiringSystemTests.Update_PreservesApplicationDetailsAfterPostingIsClosed` asserts a resolved
application entity survives its closed posting, and the admin read `WorldDataStatus.JobApplications`
lists **all** applications (pending *and* resolved). Draining them changes that read, so it is a
product decision (a retention window / cap), not a silent cleanup.

**Secondary, and bounded:** relationship edges (`NetworkId + Relationship`) rose from 6 162 to a peak
of ~7 162 then fell to 76 as the population died — edges are removed with their genoses, so they are
bounded and not part of this leak.

## 3. Measurement-scope note (per the project rule)

The reported run's `alloc_per_tick` fell **586 KB → 67 KB** while the population fell **5000 → 256**
over the same window. A late-run allocation figure is therefore partly a *smaller world*, not a
faster one. **Any allocation or tick-cost figure quoted from a long run must carry its population**
(e.g. "67 KB/tick **at population 256**, tick 100 000"), otherwise the number measures shrinkage.

## Prioritized fix list (recommendation — apply nothing here)

| # | Item | Kind | Risk |
|---|---|---|---|
| 1 | **Reproduction continuity** — decide whether health-based infertility may permanently close births; either give health a working recovery path, or change the conception health gate. | economy/balance | high |
| 2 | **Health recovery path** — the only positive health term (discretionary Health buy) is unreachable when rent+essentials consume the budget; verify whether that is intended. If not, it is a correctness bug. | correctness | medium |
| 3 | **Immigration backstop** — it pauses on unemployment > 10% and never restarts; confirm whether it is meant to offset a shrinking town. | correctness/design | low |
| 4 | **JobApplication retention** — bound the leak (destroy resolved applications after a window, or cap the count), reconciling the admin read and the persistence test. | perf/allocation (in scope) | medium |
| 5 | **Long-run population guardrail** — add an env-gated harness so equilibrium is measured in CI, not inferred. | test | low |

## Reproduce

The harness is a throwaway console project referencing `Genelife.Application` + `Genelife.Domain`
(see `docs/research/` conventions for the pattern). Raw traces for this investigation are attached to
card **t_a8ceb6ea**: `pop-trace-5000.csv` (the population series) and `archetypes-5000-10000.csv` /
`archetypes-5000-100000.csv` (the entity breakdowns).
