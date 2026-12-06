# `GET /api/household/ledger` — the caller's own household, as the M03 screen reads it

**Status:** implemented. **Scope:** the server read behind the household & lineage sheet
(`GeneLife.Desktop` `docs/household-screen.md`, item 38's prototype): the header, the members, the
period's money, the dwelling, the pantry, the lineage record and the continuity rule — **facts, never
sentences**. Every visible word is composed by the client's `HouseholdScreenModel` (AC-5).

## The endpoint

```
GET /api/household/ledger
  -> 200 HouseholdLedgerStatus
  -> 404 { "message": "Player genos is not available yet" }            (no life yet)
  -> 404 { "message": "That genos does not belong to a household." }   (no household)
```

- **Policy `AuthPolicies.Player`.** No anonymous access, and the policy is on the route, not inherited
  from the API-wide fallback.
- **Session-scoped by construction.** The route takes no genos id: the life is resolved from the
  authenticated session with the same `GetPlayerGenosNetworkId` every other `/me` read uses. There is
  no parameter an id could travel in, so a query string naming another genos is not read — a caller
  cannot ask for another life's household, wages, pantry or family record.
- **404, never an empty household.** A genos with no `HouseholdMember`, or a household entity that is
  gone, answers 404. The client renders its own `No household — this genos has no household on
  record.` line. A plausible empty household is the failure mode this rule exists to prevent.

### Why a `/me` sibling and not a widening of `/api/family/genoses/{id}/household`

`/api/family/genoses/{genosId}/household` is the **genos sheet's** read: it names a genos IN THE PATH
and serves that household's members, roles and cause lines to any player (D-V8-2 as reversed
2026-12-05). Widening it to this payload would do two things at once:

1. **Change an existing route's shape**, which every client that already reads it would have to
   follow, and
2. **publish a household's pooled cash, each member's wage, its pantry and its family record** to a
   caller who does not live in that household — the read is not redacted per viewer, so any player
   could enumerate any household's ledger by walking genos ids.

A sibling `/api/household/ledger` keeps that route exactly as it is and gives this read the same
identity rule as `/api/payslips/me` and `/api/causes/me`: the life comes from the session, never from
the request. `/api/household/...` is a household area of its own, so the path carries no `/me` segment
— the absence of an id in it is the same guarantee.

## The payload, section by section

All money is **integer cents** (`long`); no glyph, no unit text, no rounding on the wire. All ticks are
simulation ticks; `asOfTick` is the freshness stamp and `ticksPerDay` is the calendar's day length, so a
client converts time without a second calendar.

### Header (`header`)

| Field | Fact it states |
|---|---|
| `householdNetworkId` | the `Household` entity's `NetworkId` |
| `tenure` | `Tenure` token — `Dependent` / `Renter` / `Owner` / `Sheltered` |
| `propertyNetworkId`, `unitNetworkId` | the building and unit ids; `null` when the household holds no unit |
| `propertyName`, `district`, `unitNumber`, `tier` | `Property.Name` / `Property.District` / `HousingUnit.UnitNumber` / `HousingTier` token. The model holds **no street address**; the name is what exists |
| `tenancyStartTick`, `tenancyAgeDays` | `Household.MoveInTick` and `(asOfTick − tenancyStartTick) / ticksPerDay` — whole in-game days, the same day arithmetic `RentSystem` and the payslip's `PeriodDay` use. Both absent (`null`) when the household never moved in |
| `sharedCashCents` | `HouseholdFinanceService.Cash`: the pooled **adult** wallets the rent pass draws from (child wallets are excluded, as the pooling service excludes them) |
| `sharedSavingsCents` | `HouseholdFinanceService.Savings`: the fallback the same service debits |
| `rentPerMonthCents` | the lease figure, the shelter fee for a `Sheltered` household, or `0` for an owner / a dependent household / one with no unit — exactly the figure `RentSystem` charges from |
| `rentPerDayCents` | `rentPerMonthCents / daysPerMonth` rounded by `Money.Multiply` — the posting `RentSystem` actually makes (GLF-67) |
| `rentArrearsCents`, `utilityArrearsCents` | `Household.RentArrears` / `Household.UtilityArrears` |
| `memberCount` | the housing registry's own count for the household |
| `wardCount` | members below `LifeStagePolicy.WorkStartAge` — the same test `HeirResolver` uses to hold an inheritance in trust |
| `earnerCount` | members holding an `Employee` seat |
| `noUtilities` | `Household.NoUtilities`: arrears deep enough that the service was cut |

### Members (`members[]`)

One entry per **living** member, head first, then by network id.

| Field | Fact it states |
|---|---|
| `genosNetworkId`, `name`, `role`, `age` | id, `GenName.Name`, `HouseholdRole` token, `Alive.Age` |
| `jobTitle` | `Employee.Position`; **`null` for a member with no seat** — the absence the screen renders as "no income", never a zero wage |
| `wagePerDayCents` | `SalaryPerCycle / daysPerPayCycle`, the divisor `PayrollSystem.PayShift` uses; absent with `jobTitle` |
| `wagePerCycleCents` | `Employee.SalaryPerCycle`; absent with `jobTitle` |
| `healthValue` | `Health.Value`, 0–100. A continuous value — the model has no mood and no condition token |
| `nextEventCode`, `nextEventTick` | the next thing the simulation will do for this member, in the day ribbon's schedule codes: `action:<type>` for the action span in flight (whose declared end is the tick), else `payday` for an earner or `rent_due` for anyone else. `null` when nothing is scheduled — those are commitments the systems read, never predictions |

`action:<type>` uses the day ribbon's own word for the action (`action:working`, `action:eating`, …),
the codes `DayTimelineQueries.BuildCommittedLane` publishes; the action ledger's shorter span word
(`work`, `eat`) is the fallback when the live `CurrentAction` is unavailable.

### Period (`period`) — **a month, because the simulation's only period is a month**

Utilities are a monthly meter read and consumer spending is a monthly pass; rent and wages are the
same figures posted in daily slices (GLF-67). Every line is integer cents and `netCents` is exactly
`wagesInCents − rentCents − utilitiesDueCents − consumptionCents` — nothing else.

| Field | Fact it states |
|---|---|
| `periodKind` | always `month` |
| `periodNumber` | the in-game month index, 1-based (`tick / ticksPerMonth + 1`) |
| `daysPerMonth` | the calendar's month length |
| `wagesInCents`, `earnerCount` | the earners' `SalaryPerCycle / monthsPerPayCycle`, the same conversion `HouseholdFinanceService.MonthlyIncome` makes, and how many members it counts |
| `rentCents` | the month's rent, the same figure as `header.rentPerMonthCents`, stated here so the period reconciles on its own |
| `utilitiesDueCents` | the month's utility bill **net of the subsidy**, computed exactly as `RentSystem` computes it at a month boundary |
| `utilitiesWaterCents`, `utilitiesPowerCents` | the two halves of a **metered** bill: `UtilityTariff.WaterBill(meter.WaterUsage)` and `ElectricityBill(meter.ElectricityUsage)`. Both `null` for a household with no meter, whose bill is a tier estimate and has no split |
| `utilitiesSubsidyCents` | the subsidy the provider absorbs (`UtilityOptions.SubsidyBasisPoints` of the full bill) — the difference between the tariff and `utilitiesDueCents` |
| `consumptionCents` | the month's consumer pass: the sum of `ConsumptionState.LastCycleSpent`. The whole consumer basket — the component keeps no food/groceries split |
| `consumptionUnmetCents` | demand that pass could not fund: the sum of `ConsumptionState.UnmetDemand` |
| `netCents` | the arithmetic of the four lines above and nothing else |
| `nextPaydayTick`, `nextRentDueTick` | the clock's next pay-cycle and next month boundaries. A recurring window the payroll and the meter read use — not a forecast |

### Dwelling (`house`)

| Field | Fact it states |
|---|---|
| `unitNetworkId`, `propertyNetworkId`, `tier`, `unitNumber` | the unit and its building; both ids `null` when the household holds no unit |
| `capacity`, `occupantCount`, `overcrowded` | `HousingUnit.Capacity`, its cached `OccupantCount`, and `occupantCount > capacity` (the unit's own `IsOvercrowded` predicate) |
| `isCondemned` | `HousingUnit.IsCondemned` |
| `condition`, `propertyCondition` | `HousingUnit.Condition` and `Property.Condition`, each 0–1. Continuous values: the model has no condition word |
| `metered` | true when the household carries a `HouseholdMeter` — the read that makes a water/power split and a service level available at all |
| `waterService`, `electricityService` | `ServiceLevel` tokens (`Full` / `Reduced` / `CutOff`); **absent with `metered`** |
| `utilitiesArrearsCents` | `HouseholdMeter.Arrears`, the figure the cut-off ladder reads; `0` without a meter |
| `noUtilities` | `Household.NoUtilities` — service was cut, whatever the meter's level says |

### Pantry (`pantry`)

| Field | Fact it states |
|---|---|
| `hasPantry` | true when the household carries a `HouseholdPantry` at all — **an empty pantry and an absent one are different states**, and the screen states them differently |
| `foodUnits`, `householdGoods` | `HouseholdPantry.FoodUnits` (what an Eat action consumes) and `.HouseholdGoods` (what a shower consumes) |
| `lastPurchaseTick` | when the pantry was last bought into; `null` when it never was |

### Lineage (`lineage`)

The family record the relationship index holds for the caller's genos.

| Field | Fact it states |
|---|---|
| `generationCount` | how many generations the record spans — the distinct levels the record places a node at |
| `knownCount` | how many distinct people the record knows: the player, the ancestors and descendants the parent/child edges reach (bounded by a walk depth of 8), the siblings, the partners and ex-partners, and the guardians and wards |
| `nodes[]` | one entry per known person, the player's own node included |

Each node:

| Field | Fact it states |
|---|---|
| `genosNetworkId`, `name`, `age` | id, `GenName.Name`, `Alive.Age` |
| `generation` | the level relative to the player: `0` for the player, its siblings and its partners, negative for ancestors, positive for descendants. **`null` for a guardian or ward**, whose edge is a care relation and states no generation |
| `relation` | `self` / `parent` / `child` / `sibling` / `partner` / `ex-partner` / `guardian` / `ward` |
| `isPlayer` | true on the caller's own node only |
| `birthYear` | `YearOf(asOfTick − ageTicks)` — arithmetic over the stored age, so it never drifts from the `age` beside it. `null` only if the read could not place the tick |
| `deathTick`, `deathYear`, `deathCause` | the `Dead.Tick`, its in-game year and the `DeathCause` token. Absent for a living node. **Rarely present**: the engine destroys a dead genos a month after death, so a long-dead ancestor is not in the live record at all |
| `partnerships[]` | this person's partner and ex-partner edges — the material the join line is composed from |

Each partnership: `partnerGenosId`, `partnerName`, `sinceYear` (the year the pairing began — **`null`
on an ended pairing**, see the gaps), `endedYear` (the year it ended, read from the `ExPartner` edge's
own since-tick; absent while the pairing is live), `partnerDiedYear` (the partner's `Dead.Tick` year —
the fact behind "widowed"; absent while the partner is alive or already destroyed). "Widowed" and
"remarried" are the **client's** words for these three facts; the server states none of them.

The counts are the **record's, never the drawn tree's** (owner ruling, item 38 §2): the client passes
`generationCount` and `knownCount` through verbatim even when it draws fewer nodes.

### Continuity (`continuity`)

The estate/continuity rule's FIELDS (owner ruling, Memanto `219e24bd`). The client composes the
continuation sentence from them; the server publishes no sentence and no share text.

| Field | Fact it states |
|---|---|
| `heirGenosId` | the first allocation of `HeirResolver.Resolve` — the tier the record would continue as (partner, then children, then the upward tiers), resolved on the live relationship index; `null` when the plan names nobody |
| `alternateGenosId` | the second allocation of the same plan; `null` when the plan names only one heir |
| `trustReleaseAgeYears` | `LifeStagePolicy.WorkStartAge`, the age a minor's inheritance is held in trust until — the same value `EstateSettlementSystem` converts to `ReleaseAgeTicks` |

## Absence rules

**Absence is a value, not a zero.** A fact the simulation does not hold is `null`, or the enclosing
section states that it is absent, so the client's absence rules render their stated line instead of a
plausible `0`:

- a member with no seat has `jobTitle: null`, `wagePerDayCents: null`, `wagePerCycleCents: null` — the
  screen's `<role/job> · no income`, never `₡ 0.00 / wk · contributes 0 %`;
- a household with no meter has `metered: false`, `waterService: null`, `electricityService: null`,
  `utilitiesWaterCents: null`, `utilitiesPowerCents: null` — one tier estimate, no invented split;
- a household that never moved in has `tenancyStartTick: null` and `tenancyAgeDays: null`;
- a household with no pantry has `hasPantry: false`; one with an empty pantry has `hasPantry: true` and
  zero units — two different states, stated differently;
- a guardian/ward node states `generation: null`, an ended pairing states `sinceYear: null`, a living
  node states no death fields;
- no household at all is a **404**, never an empty payload.

## Gaps — facts the simulation does not hold, published as nothing

Each of these appears in the M03 fixture and **not** in this payload, because the server has no such
fact to publish. They are listed here so a missing line is a known absence rather than a silent one.

| Absent fact | Why the simulation cannot fill it |
|---|---|
| **Rooms, floor area (m²)** | `HousingUnit` holds a capacity and an occupancy count, not a plan: there is no room count and no floor area anywhere in the world model. The dwelling publishes capacity/occupants/overcrowding instead, which is the same navigational fact the model actually keeps |
| **Pantry baskets, days of cover, per-item lines** (Flour 2.4 kg, Eggs 6 left) | `HouseholdPantry` holds two unit counts (food, household goods) and a last-purchase tick. There is no basket concept, no item catalogue and no consumption rate per household, so neither a basket count nor a days-of-cover figure exists |
| **Groceries / school & fares budget lines** | The monthly consumer pass records one total per genos (`LastCycleSpent`) and an unmet figure; it keeps no food/leisure/durables split, and no school fee or fare is charged anywhere. Only the whole-basket `consumptionCents` is stated |
| **Per-member contribution share ("70 %", "100 %")** | No component holds an allowance or a share. Pooling is procedural (`HouseholdFinanceService`: head first, then adults by descending balance, then savings) — there is no per-member percentage to publish |
| **Mood / condition words** (`strained`, `steady`, `bright`, `fair`) | The model has no mood state and no condition token: `Health.Value` and `HousingUnit.Condition` are continuous numbers. The client composes any word from them (AC-5) |
| **A shortfall projection** ("next week is ₡ 61.00 short if Mira keeps missing shifts") | Nothing in the simulation projects forward. The period is arithmetic over stored values; a forecast would be an invented fact, so none is published |
| **Emigration / "abroad" flag** (Nell Voss, `emigrated`; "or Nell (sibling, abroad)") | The server has no emigration concept: a genos is born, lives and dies. There is no `Abroad`/`Emigrated` flag and no `lifeStatus` beyond alive/dead — so neither the lineage node flag nor `continuity`'s abroad field can be stated |
| **A week** (`week 11`, `rent / week`) | The calendar has a day and a month (`SimulationClock`), no week. The period is the month; the daily rent posting is published as `rentPerDayCents` instead of a weekly figure that nothing posts |
| **A street address** (`24 Kestrel Row`) | `Property` holds a name and a district; there is no street/number address and no postcode |
| **Tenancy as "6 y 2 m"** | Only the move-in tick exists. The header states that tick and its whole-day age; a years/months breakdown is the client's composition, not a stored fact |
| **The begin year of an ended pairing** | `RelationshipService.MarkExPartner` overwrites the edge's `SinceTick` with the tick it ends, so a `sinceYear` for an `ExPartner` edge would be a wrong fact. The ended pairing therefore states `endedYear` only |
| **An ancestor's death, long after it** | `Dead` is on the entity, and a dead genos is destroyed a month after death — so a long-dead ancestor is simply not in the live record. Death fields are published when the node is still there |
| **"no other children" ghost nodes, the `YOU` badge, disabled action buttons** | Pure client composition over the facts above; the server publishes no node that is not a person |

## Verification

The route's capability is a unit test: `Genelife.Domain.Tests/Api/HouseholdLedgerRouteTests.cs`
asserts the player policy is on the route and that `[AllowAnonymous]` is not. The payload itself — a
seeded household, the money arithmetic (the period's lines reconcile with its total), the absence
cases (no household → 404, a member with no wage, an empty vs absent pantry, a household with no
meter split), the lineage/continuity facts and the session scoping — can only be asserted on a
generated household, which is not a unit test, so it is not asserted in that project.

```
dotnet run --project Genelife.Domain.Tests/Genelife.Domain.Tests.csproj --no-launch-profile -- \
    -class Genelife.UnitTests.Api.HouseholdLedgerRouteTests
```
