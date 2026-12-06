# Action catalogue values — cost, duration and refusals for the kinds that declare them

**Cards:** `GLF-23` (the values) · `GLF-25` (this file) · `GLF-55` (talk has no counter-offer) · **Author:** Jim (Game Designer, `jim-mx8s1lh4`) · **Date:** 2026-12-04
**Applies to:** the kinds added by `GLF-6` (movement / use-building), `GLF-18` (object verbs) and `GLF-24` (the social intent).
**Status:** design values, dated. The catalogue owner applies them; this file does not implement anything.

Every catalogue entry carries a `costCents`, a `durationTicks` and a `refusalCode`
(`Genelife.Contracts/Player/ActionCatalogueDtos.cs:26`), and the dial renders all three. Nobody had given the new
kinds values. If the backend chooses them, the numbers are invented and tests freeze the invention. These are
chosen, with the arithmetic shown so they can be checked rather than trusted.

---

## 0. The duration field already has history — and one defect

**Correction to an earlier draft of this file.** It claimed no catalogue entry declared a duration. That was
wrong: a grep for the property name missed the named argument `durationTicks:`. The corrected claim then took two
more passes to get right, and both errors were the same kind: **I counted verbs when I should have counted sites**,
so the lifetime group was "six kinds" when it is eight (ten sites). What follows is the site table itself, so the
next reader re-derives it rather than trusting a count.

**How to re-derive:** `git show origin/develop:Genelife.Application/Services/PlayerActionService.Actions.cs |
grep -n 'durationTicks:'` returns **16 sites**; map each to its enclosing `Evaluate*`. As of `develop` (after #271):

| Line | Evaluator | Expression | Reading |
|---|---|---|---|
| `:178` | `EvaluateApplyForJob` | `offerLifetime` | **offer's life** |
| `:205` | `EvaluateAcceptJobOffer` | `Math.Max(0, offer.ExpiresTick - tick)` | **offer's remaining life** |
| `:247` | `EvaluateRequestHousing` | `offerLifetime` | **offer's life** |
| `:277` | `EvaluateAcceptLease` | `Math.Max(0, offer.ExpiresTick - tick)` | **offer's remaining life** |
| `:316` | `EvaluateMoveOut` | `travel` | action duration: the walk |
| `:377` | `EvaluateBuyItem` (goods branch) | `TravelDuration(genos, store)` | action duration: the walk to the store |
| `:395` | `EvaluateBuyItem` (grocery branch) | `TravelDuration(genos, store)` | action duration: the walk to the store |
| `:472` | `EvaluateInvitePartner` (accept path) | `invitationLifetime` | **invitation's life** |
| `:491` | `EvaluateInvitePartner` (other path) | `invitationLifetime` | **invitation's life** |
| `:514` | `EvaluateInviteCohabit` | `invitationLifetime` | **invitation's life** |
| `:592` | `EvaluateRespondToInvitation` | `Math.Max(0, invitation.ExpiresTick - tick)` | **invitation's remaining life** |
| `:610` | `EvaluateRespondToInvitation` (player's own) | `Math.Max(0, playerInvitation.ExpiresTick - tick)` | **invitation's remaining life** |
| `:633` | `EvaluateTryForChild` | `invitationLifetime` | **invitation's life** |
| `:1327` | `EvaluateGoHome` | `TravelDuration(genos, property)` | action duration: the walk |
| `:1347` | `EvaluateGoToWork` | `TravelDuration(genos, office)` | action duration: the walk |
| `:1366` | `EvaluateEnterBuilding` | `0` | instant — no length |

Totals: **5 action-duration sites** (`MoveOut`, `BuyItem` ×2, `GoHome`, `GoToWork`), **10 lifetime sites across 8
kinds** (`ApplyForJob`, `AcceptJobOffer`, `RequestHousing`, `AcceptLease`, `InvitePartner` ×2, `InviteCohabit`,
`RespondToInvitation` ×2, `TryForChild`), and **1 zero** (`EnterBuilding`). `ConsumeItem` declares none; earlier
drafts listed it because I attributed a `BuyItem` site to it without checking the enclosing method.

Two things follow, and the second is a defect to rule on, not to copy.

1. **`0` still means "no end declared"**, which the ribbon already honours
   (`GeneLife.Desktop/docs/day-ribbon.md` §3: `expectedEndTick == startTick` ⇒ the open block stops at *now*). The
   values below must keep that meaning, and the kinds with no fixed end must keep `0` rather than invent one.
2. **A lifetime is not a duration.** The dial renders `durationTicks` as "how long this takes" (`35 min` in
   GDD §7.2.2(a)'s example), but on those ten sites the field carries the *window in which the offer stands*. A dial
   row that reads "Accept the offer · 8 640 min" is quoting the offer's expiry, not an action.
   **Ruled 2026-12-04 — `GLF-27`:** `durationTicks` is the action's length only; an offer's expiry belongs to the
   surface that carries the offer id, and **all eight kinds set `0`**. That changes a frozen catalogue field's
   meaning, so it is a card, not a patch. `GLF-27`'s first check is whether the offer DTOs already publish expiry: if
   they do not, the lifetime was accidentally the only wire carrier of a fact the player can see, and the fix must
   **report a wire gap rather than lose it**.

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
| `GoHome` (= 18) | 0 | **computed**: `TravelDuration(genos, property)` — the evaluator already returns it (`Genelife.Application/Services/PlayerActionService.Actions.cs:1327`, helper `Genelife.Application/Services/PlayerActionService.Actions.cs:1395`); player 4 tiles/s (`Genelife.Domain/Map/MovementOptions.cs:6`) | `world_not_ready`, `no_household`, `not_available`, `invalid_state` (already home) | **Go home · {n} min · free** |
| `GoToWork` (= 19) | 0 | **computed**: `TravelDuration(genos, office)` (`Genelife.Application/Services/PlayerActionService.Actions.cs:1347`) | `world_not_ready`, `not_employed`, `not_available`, `invalid_state` (already at work) | **Go to work · {n} min · free** |
| `EnterBuilding` (= 20) | 0 | **0** — entering is instant; the action it starts carries its own duration (`Genelife.Application/Services/PlayerActionService.Actions.cs:1352-1369`) | `malformed_payload`, `target_required`, `target_not_found`, `not_available`, `out_of_range` | **Enter {building} · now · free** |
| `Sleep` | 0 | **computed to 06:30**: `(2600 − asOfTick mod 9600 + 9600) mod 9600`, and `9600` if that is `0` | `world_not_ready`, `genos_not_found`, `not_owner`, `out_of_range`, `invalid_state`, `stale_sequence` | **Sleep until 06:30 · free** |
| `Shower` | 0 | **100** = 15 in-game min | `world_not_ready`, `genos_not_found`, `not_owner`, `out_of_range`, `invalid_state`, `stale_sequence` | **Shower · 15 min · free** |
| `UseToilet` | 0 | **33** = 5 in-game min | same as `Shower` | **Use the toilet · 5 min · free** |
| `TalkToGenos` (= 21) | 0 | **100** = 15 in-game min. **Radius: 3 tiles, Chebyshev — provisional** (`TalkRadiusTiles = 3`, #280): the backend had to choose it because this table named `out_of_range` without a radius and the codebase has no social radius to reuse. It is a **value to correct, not a fact** — the next person should read a number with an owner, not a constant with none | `world_not_ready`, `genos_not_found`, `not_owner`, `invalid_state` (target absent), `out_of_range` (beyond 3 tiles), `stale_sequence` | **Talk to {name} · 15 min · free** |

**Status of these three — executable, not declared:** the enum members and their evaluators are on `develop`
(`GLF-6`, #271), and the commit paths are too. `GoHome` / `GoToWork` start the walk through
`WalkCommand.TryStart` (`GLF-26`, #278) and `EnterBuilding` enters through `UseBuildingCommand.TryEnter`
(`GLF-28`, #286) — the same commands `MoveIntent` and `UseBuildingIntent` use, so there is one commit path per
verb and the dial has no routing special case. On commit the walk's `durationTicks` reaches `CurrentAction` in
**seconds** (§3.2), which is what makes the dial's "{n} min" and the ribbon the same fact rather than two
promises. `Sleep` / `Shower` / `UseToilet` commit the same way (`GLF-18`, #284). Nothing in this table is
declared-but-not-executed any more; an earlier draft of this paragraph said otherwise and stopped being true
at #278.

**`TalkToGenos` is on `develop`** (`GLF-24`, #280) — its radius is still provisional rather than measured, which
is why it is marked as a value with an owner to correct.

**`talk` has no counter-offer in V1, and that is a decision rather than a missing system.** Talking to a
resident is a verb that **cannot be refused by the person you talk to**: the evaluator's target path answers
`invalid_state` (no target chosen, the resident is not here, yourself) or `out_of_range` (beyond the provisional
3-tile radius) and, behind those, only the standard guards every kind carries — **never `declined`**. The reason is scope, not oversight — a "no" needs consent or relationship logic, V1 has
neither a relationship model nor a social-need system, and the backend deliberately declined to reuse the
partnership consent model for a conversation. A refusal code that nothing can emit is the same defect as an
affordance the server cannot evaluate: it promises a line the player will never see, so the dial offers no
"they might say no" affordance for talk and the absence is the honest state. **The vocabulary keeps
`declined` anyway, because another verb does have a producer** — `RespondToInvitation` rejects a partnership
invitation with `PlayerActionResult.Reject(PlayerRefusal.Declined, …)`
(`Genelife.Application/Services/PlayerActionService.Actions.cs:1105`). If relationships ever land, `talk`
gains **the same producer as the consent path**, not a new refusal code. (The venue tables' `talk` is a
different verb: a presence activity with no target, see §2's object vocabulary — this passage is about
`TalkToGenos`, the targeted intent the dial offers.)

**`Sit` is not in this table because it is not a kind.** `ActionType` is exactly
`Idle, Sleeping, Showering, Eating, UsingToilet, Working, Studying` (`Genelife.Domain/Enums/ActionType.cs:2-11`);
there is no sitting, no recovery mechanic, and nothing a `Sit` verb would change. A verb that changes nothing is a
disabled control with a reason — a defect under GDD §7.7.5. The home sofa is drawn as geometry and carries no tag
(`GeneLife.Desktop/docs/track05-interiors-spec.md` §2).

---

## 3. The rules these values obey (rules, not notes)

1. **`0` means "no end declared", never "zero minutes".** `EnterBuilding` is `0` because entering is instant; the
   client renders **now**, never "0 min". The ribbon already honours `0` as "no forward end promised". It carries two
   readings — *no end declared* on the ribbon and *no action length* on the dial — and they are the same fact said
   twice, which is only safe because both are true.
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
   no relationship model and no social-need system in this card. Its outcome is the committed span on the ribbon.
   **No bell row, ruled 2026-12-04:** the bell groups *town-level* facts (rent, work, arrivals); a resident-to-resident
   conversation is not a town event, and putting it there would turn the bell into a feed — exactly what the five-row
   cap exists to prevent. If talk ever feels thin, the answer is a social system card, not a bell row.
6. **Computed durations are computed server-side, never estimated by the client.** `GoHome` / `GoToWork`'s path cost and `Sleep`'s
   end are server arithmetic; the client renders the result and never derives its own.

---

## 4. Refusals — the part a future implementer gets wrong

Two vocabularies, one rule: **the server sends a code; the client owns the words.**
`docs/GDD/mockups/assets/refusal-reasons.json` holds a closed set of **10 reasons** (`no_money`, `no_stock`, `not_here`,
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
   **Why `invalid_state` and not a new reason, ruled 2026-12-04:** `not_here` is wrong (you cannot go to someone who
   is gone), `expired` is wrong (a person is not an offer), `declined` is wrong (absence is not refusal). *Not_ready*
   — "That can't happen right now" — is literally true, offers no misleading affordance, and costs nothing. **Do not
   add a reason for one verb's edge case:** the vocabulary grows only when a *class* of refusal appears, and a
   resident walking away between render and commit is a moment, not a class. Do not "improve" this.
4. **`target_required` → *not_yours* and `target_not_found` → *expired* misdescribe two `EnterBuilding` facts.**
   "Choose a building to enter" is not "That isn't yours to do", and "That building no longer exists" is not "That
   offer has lapsed". Same defect class as trap 3: both should be **`invalid_state`** → *not_ready*, so the line is
   true and carries no affordance. The codes are canonical and already mapped, so this is an evaluator change, not a
   vocabulary change. **Ruled 2026-12-04, folded into `GLF-28`:** both become `invalid_state`.
5. **"You need to be there" is `out_of_range` → *not_here*, and its affordance is "Go there · n min".** Both a
   movement refusal and a "target not visible" refusal land here; the affordance is the same.
6. **`declined` is absent from `TalkToGenos`' row because that verb has no producer for it** — a code nothing can
   emit promises a line the player will never see (the decision, and its reason, are stated once in §2 above: talk
   cannot be refused in V1). **The code itself is not dead and must not be deleted:** the consent path emits it when
   a partnership invitation is rejected (`PlayerActionResult.Reject(PlayerRefusal.Declined, …)`,
   `Genelife.Application/Services/PlayerActionService.Actions.cs:1105`). Do not put it back on `talk` without a
   social-system card that gives the verb a producer.
7. **No new code without a mapping test, and no new reason without one either.** Both live in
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
| `stale_sequence` | *already_done* | "You have already done that" | — |
| `no_household` | *not_ready* | "That can't happen right now" | — |
| `not_employed` | *not_ready* | "That can't happen right now" | — |
| `malformed_payload` | *not_ready* | "That can't happen right now" | — |
| `target_required` | *not_yours* | "That isn't yours to do" — **misdescribes it** (trap 4) | — |
| `target_not_found` | *expired* | "That offer has lapsed" — **misdescribes it** (trap 4) | — |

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
