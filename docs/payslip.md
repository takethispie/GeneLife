# The payslip — one artifact, or a card?

_Design ruling for `GLF-62`. 2026-12-04. **Docs only**: no code, no gate, no test, no schema, no endpoint._

The next milestone's exit row 2 reads *"a real shift pays real wages, visible as a payslip"*. Nothing in either repo is a payslip today. A milestone that names an artifact nobody can point at is the defect class this floor keeps paying for, so the word is pinned here before any card builds against it.

This page exists so that **`payslip` resolves to exactly one definition in this repo**. It sits at `docs/` beside `action-catalogue-values.md` for the same reason that page does: a design claim that gates and cards will cite needs a dated home of its own, not a paragraph buried in a roadmap.

## 1. What a payslip is

**One document per employee per pay cycle** — a record of what *that cycle* paid *that person*, still readable after the cycle has ended.

| Field | Meaning |
| --- | --- |
| employer | the company that funded the wage |
| period | the pay cycle the money belongs to |
| gross | contracted pay for the cycle |
| income tax withheld | employee side |
| pension withheld | employee side **only** |
| net | what reached the wallet |
| paid at | the tick the credit happened |
| part-paid remainder | what the cycle owed but could not fund |

The last row is not decoration. `PayrollSystem` scales every line by the company's available cash (`Genelife.Application/Systems/PayrollSystem.cs:98-100`) and emits a deferred event for the shortfall (`:174-179`). A "payslip" that shows only a net is **wrong in exactly the cycles a player most needs to understand**, which is the cycle where the company could not pay.

## 2. The two facts on the nearest shelf

- **`salary_per_cycle`** — a cause fact (`Genelife.Application/Causes/CauseReadModel.cs:198-203`, built in `AddWork`): `employee.SalaryPerCycle` in cents, subject `work`, `sinceTick` = `HiredAtTick`. It is **gross, per cycle, and forward-looking**: what you will be paid while the contract holds, not what a cycle paid.
- **`ledger_entry`** — a cause fact (`CauseReadModel.cs:103-121`): the most recent ledger entry naming this genos, subject = the `LedgerKind` token, signed from the genos' point of view.

Both are served to a player through `GET /api/causes/me` (`Genelife.API/Endpoints/Wolverine/CauseEndpoints.cs:28-31`, `AuthPolicies.Player`), so accessibility is not the problem. The content is.

## 3. Verdict: they are not a payslip

**No.** A rate plus a last-transaction line does not add up to a document, for four reasons a hostile read can check:

1. **`ledger_entry` is not the wage entry — any movement replaces it.** The fact is `ledger.Recent(take: 1, entityId: networkId)` with **no kind filter** (`CauseReadModel.cs:103`). Buy bread for 12 ¢ and the wage line becomes `ConsumerSpending`. `take: 1` means the payload carries no history at all, so there is nothing to fall back to.
2. **The ledger cannot state withholding.** The net credit is the only entry that names the employee (`PayrollSystem.cs:118-126`, `ToNetworkId` = the genos). Income tax and pension are debited to `Government` and the pension fund (`:135`, `:153`), so those entries name no employee. `gross − tax − pension = net` is not derivable from the ledger: it can offer one entry, and the only per-cycle number it carries is net.
3. **The source is not a record.** The cause reads `FinanceLedger`, an in-memory ring buffer of 10 000 entries whose own header says it is *"a cache for the admin; the event stream is the durable source of truth"* (`Genelife.Domain/Economy/FinanceLedger.cs:6-12`). A payslip is a record of a past cycle; a ring buffer is not a record.
4. **The only history that used to be player-reachable is the same buffer, and it is not self-scoped.** `GET /api/economy/ledger?entityId=` (`Genelife.API/Endpoints/Wolverine/EconomyEndpoints.cs`) carried no `[Authorize]`, so it fell back to `RequireAuthenticatedUser` — a `Player` role passed, and `entityId` was any genos. **That stopped being true at #306 (`3148fb7`, GLF-65): the route is now `[Authorize(Policy = AuthPolicies.Admin)]`, so a player cannot reach it at all.** It is an operator read whose audience is now stated on the route, not a player surface, and it must not be the thing a payslip is built on. *(Flagged to god as a sibling of the `GLF-53` class; not carded from here.)*

## 4. Where the payslip's content already is

One event carries every field in §1 except the employer-side split and the period label:

```csharp
public record WagesPaid(
    ulong CompanyId, ulong GenosId, long GrossCents, long NetCents,
    long TaxCents, long PensionCents, long Tick);
```

`Genelife.Messages/Events/EconomyEvents.cs:3-10`, emitted once per paid employee per cycle at `PayrollSystem.cs:182-189`.

- It **is** persisted: `SimulationEventWriter` excludes only `ShiftStarted`/`ShiftEnded`/`TickCompleted` (`Genelife.Infrastructure/Services/SimulationEventWriter.cs:39-44`) and appends the rest (`:199-212`). Durability is best-effort — a batch is dropped when the store is unavailable (`:113-121`) — which is good enough for a payslip and must be said rather than assumed.
- **Nothing reads it.** No endpoint, no read model, no cause code, and it never reaches the bell: the digest resolves a subject from `*NetworkId`-named properties (`Genelife.API/Digest/DigestEventClassifier.cs:78-156`) while this event's are `GenosId`/`CompanyId`, so the classifier returns `null` and drops it (`:154`).
- It has **one defect for this use**: `PensionCents` is the employee *and* employer contribution added together (`PayrollSystem.cs:161`, `:188`). A payslip must never print an employer cost as a deduction. The split exists inside `PayrollSystem` and is lost at the event boundary.

## 5. The ruling

**A real per-cycle pay document is owed.** `salary_per_cycle` + `ledger_entry` are a contract rate and a last-transaction line; neither is a payslip, and no rewording makes them one.

But it is a **read, not a new simulation concept**. The content already exists, retained, in `WagesPaid`. The smallest honest follow-up is a player-scoped read of the caller's own last N pay cycles over that event — splitting the pension figure at the source — served where the player already reads money, beside `/api/causes/me`, not as a new admin route. That card comes **after** this one; nothing here specifies its shape.

Two shortcuts to refuse, written down so they are not proposed again:

- **Do not "make the cause enough"** by raising `take` on the `ledger_entry` fact or adding a `WagesPaid` kind filter to it. It is still the ring buffer, and a payslip may have been evicted by the time a player looks.
- **Do not un-drop `WagesPaid` into the bell** by renaming its properties to `*NetworkId`. The bell is counts and grouping with no amounts (D2), and every wage payment would land there for every genos. A payslip is one person's document, not a town-wide notice.

## 6. The clock dependency (named, not decided)

- A pay cycle is **864 000 ticks** (`Genelife.Domain/SimulationClock.cs:16`); at the loop's fixed **20 ticks/s** (`:32`) that is **43 200 s = 12 real hours**.
- A day is `TicksPerMonth / DaysPerMonth` = **9 600 ticks = 480 s = 8 real minutes** (`:15`, `:24`, and the formula at `:84`).
- Payroll's cadence is that interval with **offset 0** and no constructor override in the engine (`PayrollSystem.cs:28`, `:32`, `:40`; registered bare at `Genelife.Application/Services/SimulationEngine.cs:625`), and a staggered cadence *"never fires during the first month"* (`Genelife.Application/Systems/ISimulationSystem.cs:17-21`). So the first pay run is at **tick 864 000**, twelve real hours after the world starts, and every twelve hours after that.

What that means for the milestone, stated plainly: **a payslip can exist, be correct, and still be invisible inside one session.** A player joining a fresh world waits 12 real hours for their first one; a player joining eleven hours fifty minutes into a cycle sees one in ten minutes. Which of those the milestone accepts is a **rate** question — the PO's, on `GLF-64` — and is deliberately not decided in this document. What is decided here is the artifact, not the cadence.

## 7. What this document does not claim

- It does not claim a player can hold a job today. The absence of a player shift is `GLF-58`'s row 2 verdict and is not re-derived here.
- It does not claim any of the fields in §1 is readable by a player now — they are readable by an operator, or not at all.
- It does not decide the pay-cycle length, propose a rescale, or touch the milestone's exit rows.
- It does not specify, and does not pre-approve, the follow-up card in §5.
