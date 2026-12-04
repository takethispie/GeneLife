# Action catalogue values — cost, duration and refusals for the kinds that declare them

**Cards:** `GLF-23` (the values) · `GLF-25` (this file) · **Author:** Jim (Game Designer, `jim-mx8s1lh4`) · **Date:** 2026-12-04
**Applies to:** the kinds added by `GLF-6` (movement / use-building), `GLF-18` (object verbs) and `GLF-24` (the social intent).
**Status:** design values, dated. The catalogue owner applies them; this file does not implement anything.

Every catalogue entry carries a `costCents`, a `durationTicks` and a `refusalCode`
(`Genelife.Contracts/Player/ActionCatalogueDtos.cs:26`), and the dial renders all three. Nobody had given the new
kinds values. If the backend chooses them, the numbers are invented and tests freeze the invention. These are
chosen, with the arithmetic shown so they can be checked rather than trusted.

---

## 0. Why these are the first durations on the floor

No catalogue entry declares a duration today. `ActionEvaluation.Allow` defaults
`durationTicks = 0` (`Genelife.Application/Services/ActionEvaluation.cs:25-30`), and **no** `Evaluate*` in
`Genelife.Application/Services/PlayerActionService.Actions.cs` overrides it — the only values passed are costs
(`:243`, `:273`, `:346`, `:373`, `:391`). The field has existed and reported zero since the catalogue was written.

That matters because `0` is not neutral: it already carries the ribbon's meaning **no end declared**
(`GeneLife.Desktop/docs/day-ribbon.md` §3 — when `expectedEndTick == startTick` the open block stops at *now*,
because no forward end was promised). So the first declared durations on this floor must not break that convention, and
the kinds that genuinely have no fixed end must keep `0` rather than invent one.

---

## 1. The time arithmetic (fixed, not chosen)

| Fact | Value | Where |
|---|---|---|
| Day length | **9,600 ticks** | `TicksPerMonth 288_000 / DaysPerMonth 30` — `Genelife.Domain/SimulationClock.cs:15,24,84` |
| Simulation rate | **20 ticks / second** | `Genelife.Application/Services/SimulationLoop.cs:14` |
| One in-game minute | **6.667 ticks** (= 20/3) | 9,600 ÷ 1,440 |
| One in-game hour | 400 ticks | 9,600 ÷ 24 |
| 06:30 on the clock | **tick 2,600** | 6.5 h × 400 |
| `CurrentAction.TimeRemaining` unit | **seconds** | `Genelife.Application/Systems/WorkScheduleSystem.cs:145` (`shiftLength / TicksPerSecond`) |

So: **ticks = in-game minutes × 20/3**, and **seconds = ticks / 20**.

---

## 2. The values

Costs are `CostCents`; durations are `DurationTicks`; "computed" means the server calculates it from the
target (the same way `TimeRemaining` is computed for shifts) — it is not a constant to hard-code.

| Kind | Cost | `durationTicks` | Refusal codes (all canonical, see §4) | The one dial line |
|---|---|---|---|---|
| `Move` | 0 | **computed**: `pathTiles / speed × 20` — player 4 tiles/s (`Genelife.Domain/Map/MovementOptions.cs:6`), commute 3 (`Genelife.Domain/Map/CommuteOptions.cs:13`) | `world_not_ready`, `genos_not_found`, `not_owner`, `out_of_bounds`, `invalid_state`, `stale_sequence` | **Go to {place} · {n} min · free** |
| `EnterBuilding` | 0 | **0** — entering is instant; the action it starts carries its own duration | `world_not_ready`, `building_not_found`, `genos_not_found`, `not_owner`, `out_of_range`, `role_not_allowed`, `not_available` | **Enter {building} · now · free** |
| `Sleep` | 0 | **computed to 06:30**: `(2600 − asOfTick mod 9600 + 9600) mod 9600`, and `9600` if that is `0` | `world_not_ready`, `genos_not_found`, `not_owner`, `out_of_range`, `invalid_state`, `stale_sequence` | **Sleep until 06:30 · free** |
| `Shower` | 0 | **100** = 15 in-game min | `world_not_ready`, `genos_not_found`, `not_owner`, `out_of_range`, `invalid_state`, `stale_sequence` | **Shower · 15 min · free** |
| `UseToilet` | 0 | **33** = 5 in-game min | same as `Shower` | **Use the toilet · 5 min · free** |
| `TalkToGenos` | 0 | **100** = 15 in-game min | `world_not_ready`, `genos_not_found`, `not_owner`, `invalid_state` (target absent), `out_of_range` (target not visible), `declined` (blocked/refused), `stale_sequence` | **Talk to {name} · 15 min · free** |

**`Sit` is not in this table because it is not a kind.** `ActionType` is exactly
`Idle, Sleeping, Showering, Eating, UsingToilet, Working, Studying` (`Genelife.Domain/Enums/ActionType.cs:2-11`);
there is no sitting, no recovery mechanic, and nothing a `Sit` verb would change. A verb that changes nothing is a
disabled control with a reason — a defect under GDD §7.7.5. The home sofa is drawn as geometry and carries no tag
(`GeneLife.Desktop/docs/track05-interiors-spec.md` §2).

---

## 3. The rules these values obey (rules, not notes)

1. **`0` means "no end declared", never "zero minutes".** `EnterBuilding` is `0` because entering is instant; the
   client renders **now**, never "0 min". The ribbon already honours `0` as "no forward end promised".
2. **A declared duration must be set on the action, in seconds.**
   `CurrentAction(type, durationTicks / 20f)` — `TimeRemaining` is seconds (`Genelife.Application/Services/SimulationLoop.cs:14`). Today
   `UseBuildingIntent` passes `0f` (`Genelife.Application/Services/SimulationEngine.cs:1758`). Without this, the dial promises "15 min" and the
   ribbon promises nothing; they are the same fact and must not disagree.
3. **Cost `0` renders as "free", never `₡ 0.00`.** `CauseLine.Money(0)` would print `0.00`, which reads as a price.
   Zero is a fact, but a price of zero is noise.
4. **One entry per kind, so one duration per kind.** The catalogue answers one `ActionCatalogueEntry` per
   `PlayerActionKind` (`Genelife.Application/Services/PlayerActionService.Actions.cs:113-127`). That is why there are three object kinds rather than one
   `UseObject`: a single kind would carry one duration for a 15-minute shower and a 5-minute toilet at once. The
   payload still names the object, so the object vocabulary stays the one source of verbs.
5. **No stat hangs on any of these.** `TalkToGenos` in particular changes no need, relationship or wallet — there is
   no relationship model and no social-need system in this card. Its outcome is the committed span. If a talk must
   appear in the town bell, that needs a simulation event kind and a digest mapping: a separate change, not a number
   here.
6. **Computed durations are computed server-side, never estimated by the client.** `Move`'s path cost and `Sleep`'s
   end are server arithmetic; the client renders the result and never derives its own.

---

## 4. Refusals — the part a future implementer gets wrong

Two vocabularies, one rule: **the server sends a code; the client owns the words.**
`GDD/mockups/assets/refusal-reasons.json` holds a closed set of **10 reasons** (`no_money`, `no_stock`, `not_here`,
`not_open`, `already_done`, `not_yours`, `expired`, `busy`, `declined`, `not_ready`) and a frozen table of **33 wire
codes**, each mapped to one reason. `not_yours` and `already_done` are **reasons, not codes** — there is no
`not_yours` code. The guard is `Genelife.Domain.Tests/Docs/RefusalMappingTests.cs`.

**The traps, as rules:**

1. **A dwelling you do not rent is refused with `not_owner`, not `not_yours`.** `not_owner` → reason *not_yours*
   ("That isn't yours to do"). Never add a `not_yours` code.
2. **"Already doing that", an absent target, or a plan that changed under the client is `invalid_state`**
   (→ *not_ready*, "That can't happen right now"). Do **not** reach for `stale_sequence`: that code means a stale
   *hub intent sequence* and maps to a different reason (*already_done*). Two different facts, two different codes.
3. **`target_not_found` → *expired* ("That offer has lapsed").** Use it only when the thing really is an offer that
   lapsed. It is **wrong** for a person who is no longer around — that is `invalid_state`.
4. **"You need to be there" is `out_of_range` → *not_here*, and its affordance is "Go there · n min".** Both a
   movement refusal and a "target not visible" refusal land here; the affordance is the same.
5. **No new code without a mapping test, and no new reason without one either.** Both live in
   `refusal-reasons.json` and are guarded in both directions. An unknown code on the client is a **version-skew
   state** — say so and re-request; never improvise a sentence.

Codes used above, and the reason each renders (nothing new, so `RefusalMappingTests` is untouched):

| Code | Reason | Player line | Affordance |
|---|---|---|---|
| `world_not_ready` | *not_ready* | "That can't happen right now" | — |
| `genos_not_found` | *not_ready* | "That can't happen right now" | — |
| `invalid_state` | *not_ready* | "That can't happen right now" | — |
| `not_owner` | *not_yours* | "That isn't yours to do" | — |
| `out_of_range` | *not_here* | "You need to be there" | Go there · n min |
| `out_of_bounds` | *not_here* | "You need to be there" | Go there · n min |
| `building_not_found` | *not_here* | "You need to be there" | Go there · n min |
| `role_not_allowed` | *not_open* | "That isn't open right now" | — |
| `not_available` | *not_open* | "That isn't open right now" | — |
| `declined` | *declined* | "They said no" | — |
| `stale_sequence` | *already_done* | "You have already done that" | — |

Pipeline-level codes (`unauthenticated`, `payload_too_large`, `rate_limited`, `queue_full`, `malformed_payload`) apply
to every kind at the command layer and are not per-kind values.

---

## 5. What this file does not do

- It does not implement a kind, an `Evaluate`, a payload or a gate. The catalogue owner applies the table.
- It adds **no code and no reason**; if a design needs one, that is a change to `refusal-reasons.json` plus its
  guard, in one commit, with the mapping test updated.
- It does not re-open any routing or vocabulary decision: the object vocabulary and the inert-object rule live in
  `GeneLife.Desktop/docs/track05-interiors-spec.md`; the catalogue shape and its AC-4a parity guard are frozen
  (`Genelife.Domain.Tests/Player/ActionCatalogueTests.cs:28`).
