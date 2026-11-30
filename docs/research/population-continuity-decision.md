# Population continuity — keep the conception gate, fix the health-recovery path, add a continuity backstop

**Author:** @tech-leader · **Date:** 2026-11-29 · **Branch:** `docs/tech-leader/population-continuity-decision`
**Answers:** card `t_01d94e88` — *"births + immigration both stop — reproduction/health continuity needs a product decision"*
**Builds on:** PR #161 / `docs/research/population-die-off-investigation.md` (card `t_a8ceb6ea`) — the measured 5000 → 255 die-off.

---

## 1. Ruling

**The 5000 → 255 decay is a defect with two separable causes. Neither is fixed by retuning a target band.**

1. **The conception health gate is correct design and stays.** `ReproductionOptions.MinimumConceptionHealth = 50`
   is a meaningful precondition (health is the bridge between the economy and the lifecycle — `HealthSystem` doc),
   and removing it does not save the town anyway: the die-off's own control arm shows births resume but the
   population **still declines** (deaths outrun births+immigration). Option (b) — *remove the gate* — is **rejected**
   as a fix.

2. **The health model's recovery path is unreachable by construction — this is a correctness defect, not a balance
   band.** The engine *does* model health recovery (two paths: housing quality in `HousingModifierSystem`, and a
   paid `Health` purchase in `ConsumerSpendingSystem` → `HealthSystem`). In the running economy **neither can fire for
   any household that pays more than Shelter-tier rent**, so health is monotonically non-increasing for ~the whole
   population, which closes the gate permanently. A modelled mechanism that cannot operate in any observed state is a
   bug, not a harsh equilibrium.

3. **A population-continuity backstop is missing.** The GDD names **births *and* immigration** as the continuity
   paths (§4.5/§4.6) and its vignettes assume a town that persists across a decade (§11.2/§11.4). Today the engine
   can reach **extinction silently**: nothing pauses, warns or fails, and there is no long-run gate that would notice.

**Decision.** Fix the reachability defect (W1), keep the gate, and add an explicit continuity backstop + a long-run
guardrail (W2). **No balance number is retuned by this card** — the target population band, and any fertility /
mortality / wage rate, remain **PO-owned** (§5).

The card's option (a) is therefore **half-adopted** — health-based infertility is intended *as a transient*, not as a
population-wide permanent closing — and option (c) is **adopted** as the guardrail.

---

## 2. What was measured (and what I re-verified in code)

The die-off card measured the trajectory and the chain. I re-read the three systems it names and confirmed every link
against the current `develop` sources; the numbers below are **code truth from this worktree**, not restated from the
investigation:

| Fact | Source (current `develop`) |
|---|---|
| The only *purchase-based* positive health term is `+1.5` | `HealthSystem.cs` — `drift += 1.5f` gated on `ConsumptionState.HealthPurchased` |
| Housing quality also drives health: Comfortable `+0.1`, Luxury `+0.2`, Basic `0`, Shelter `−0.4` | `HousingModifierSystem.BaseFor(HousingTier)` |
| Monthly consumption budget `230`; essentials `Food 45% + Hygiene 15% = 60%` | `EconomyOptions` — `MonthlyConsumptionBudget`, `FoodShare`, `HygieneShare` |
| Rent ladder: Shelter `10`, Basic `120`, Comfortable `200`, Luxury `360` | `HousingTierPolicy.BaseRent` |
| Conception gate `health >= 50` | `ConceptionSystem.Eligible`, `ReproductionOptions.MinimumConceptionHealth` |
| Immigration pauses when unemployment `> 10%` and needs a housing vacancy | `PopulationInflowSystem`, `ImmigrationPolicy.UnemploymentPauseThreshold` |
| Immigration target is seeded to the **initial** population (5000) and 2 %/yr budget | `PopulationGenerator` (`Immigration.TargetPopulation = Index.TotalLiving`), `ImmigrationPolicy.AnnualArrivalShare = 0.02m` |

Mechanisms tie out exactly with the investigation: eligible mothers `719 → 0` by year 15, `HealthPurchased` set for
≤22 of ~5000 genoses (0 most months), arrivals frozen at 159. **I did not re-run the 100k harness** — the die-off
card owns that measurement and its traces; this ruling runs on the code paths, which are the thing the ruling changes.

---

## 3. Root cause: the discretionary waterfall starves Health below Shelter-tier rent

`ConsumerSpendingSystem.Spend` builds the monthly pool like this (with `wallet ≥ budget`, the best case):

```
available     = min(wallet, budget)                     = 230
requiredBudget= min(available, (0.45+0.15)·230)          = 138     // food + hygiene, protected
remaining     = available − requiredBudget − rent        = 92 − rent   // discretionary pool
leisureBudget = min(remaining, 0.20·230 = 46)            // Leisure taken FIRST
healthBudget  = min(remaining − leisureBudget, 0.10·230 = 23)   // Health only from what Leisure leaves
durableBudget = remaining − leisureBudget − healthBudget
```

The ordering spends Leisure to its **full share** before Health sees anything. So:

> **Health is purchased only when `remaining > 46`, i.e. when `rent < 46`.**

The rent ladder starts at **120** for Basic. **Every household above Shelter tier therefore has a structurally empty
Health budget**, regardless of income or wealth — a Comfortable renter on a high wage, with a full wallet and a full
savings account, still cannot buy medical care. Only ~22 Shelter households ever do; that reproduces the
`HealthPurchased ≤ 22 of 5000` figure the investigation measured.

Add the non-purchase penalties — poverty `−0.3` (`HealthSystem.IsPoor`), unmet needs `−0.5`, Shelter drift `−0.4` —
and the net health drift for an ordinary working-age adult in Basic housing is about **−0.3 to −0.8 / month**: a
guaranteed slide from ~94 to the floor, which is exactly the measured `94 → 41 @ 5y → 8 @ 10y → ~1 @ 20y`.

Two consequences follow directly:

1. The **`+1.5` care term is dead code in practice.** It is documented and tested as the care path, and it can only
   fire for one housing tier. The `HealthShare = 0.10` the options declare is never honoured for a normal household.
2. The **conception gate is not a gate, it is a floor.** With recovery unreachable, health is monotone non-increasing
   for nearly everyone, so `health ≥ 50` fails population-wide within one generation — the `719 → 0` cliff.

**Why this is correctness and not balance.** We are not asking whether health *should* target a value. We are saying
that the waterfall's own declared intent (`HealthShare`, the "discretionary pool" comment, the `HealthPurchased` flag,
the `MedicalCarePurchased` / `HealthRestored` events) is **contradicted by its arithmetic** for every tier above
Shelter. The fix is to make the declared mechanism reachable; it changes no target band.

The deeper driver the investigation flagged (net-negative vital rates even with the gate open) is **not** settled
here — it is exactly the kind of rate judgement that belongs to the PO (§5).

---

## 4. Decision and workstreams

### W1 — make health recovery reachable (correctness, in scope)

The discretionary pool must be distributed across its declared shares instead of feeding Leisure first and starving
Health. Concretely: when `remaining` is smaller than `LeisureShare + HealthShare + DurableShare`, split it
**proportionally** (or fund Health before Durable and no later than Leisure), so a normal household in Basic or
Comfortable housing actually buys some care — honouring `HealthShare` as intent.

- **Local change**: `ConsumerSpendingSystem.Spend` only. No new systems, no schema, no balance number.
- **Keep** the essential protection (food/hygiene first) and the rent-priority rule exactly as they are.
- **Do not** touch `ReproductionOptions` — the gate stays at 50.
- **Evidence the fix landed**: a test that a non-Shelter household on the median wage sets `HealthPurchased` at least
  sometimes, and that `MedicalCarePurchased` is emitted for > a token handful of genoses; plus a re-run of the die-off
  harness showing average health no longer floors near 1 for the working-age cohort.
- **Explicitly not the goal**: reaching an equilibrium population. W1 makes a dead mechanism live; it does not promise
  a particular curve.

### W2 — population-continuity backstop + long-run guardrail (guardrail design, in scope)

1. **Continuity inflow.** When the living population falls below a continuity floor, immigration may resume even while
   the unemployment pause is set — the pause is a labour-market signal, not a reason to let the town die. Keep the
   annual budget and the housing-vacancy requirement; only override the *pause*.
2. **Long-run guardrail.** Add an env-gated harness/assertion (the die-off harness is the template) that fails if a
   long run reaches extinction, so a regression is **loud** instead of silent. This is a test addition, not a rate.

### 5. What this card does **not** decide (PO-owned)

- The **target population band** and any retune of `MonthlyConceptionChance`, `MinimumConceptionHealth`, mortality or
  wage rates. Standing ruling: balance work is out of scope. The decision above deliberately picks the *reachability*
  half and leaves the *target* half where it belongs.
- Whether the economy as a whole should be net-positive on vital rates. W1 may not be sufficient to stop the decline;
  that judgement needs the PO, and it needs W1 done first or it will be made on a still-dead mechanism.

---

## 6. Follow-ups

Two cards are opened as children of `t_01d94e88` and stay gated until this ruling is ratified:

| Card | Scope | Assignee |
|---|---|---|
| **fix(sim): health recovery unreachable below Shelter-tier rent** | W1 | main-dev |
| **feat(sim): population-continuity backstop + long-run extinction guardrail** | W2 | main-dev |

The JobApplication retention leak and the perf-scope note from the parent card are separate (`t_b3bc1082`) and are not
touched here.

---

## 7. Reproduce the reachability argument

No harness needed — it is arithmetic on two config tables and one ordering:

```
rent < available − requiredBudget − leisureShare·budget   →   rent < 230 − 138 − 46 = 46
```

`HousingTierPolicy.BaseRent` gives `120 / 200 / 360` for Basic / Comfortable / Luxury. `ConsumerSpendingSystem.Spend`
spends Leisure before Health. Therefore `HealthPurchased` is false for every tier above Shelter, which the die-off
run measured directly (`≤ 22 of ~5000`). To confirm on the live engine, set a breakpoint (or a counter) on the
`case "Health"` arm of `ConsumerSpendingSystem.Buy` and read the housing tier of the callers.
