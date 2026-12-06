# Gameplay continuity on logout — options, fit, complexity, implementation

**Status:** research, for the PO to rule.
**Author:** roberto · 2026-11-28
**Scope:** design + implementation-surface analysis only. No code changes, nothing in the balance or
performance area (standing product ruling).

> **PO DECISION — 2026-11-28.** Offline player genoses take **no need decay at all**, and behave like
> other NPCs for **everything else** until the player returns. That is option 2 (freeze) for needs
> plus option 1 (NPC parity) for the rest — not option 3. §4's recommendation is superseded; the
> implementation surface, edge cases and accepted consequences are in §5.1.

---

## 0. The status quo, measured — and why it matters

The question "what should happen when the player logs off" is not a greenfield choice. The code
already picks an answer today, and it is the one the theme exists to avoid: **the player's genos
decays and dies of idleness.**

| System | Query filter | Consequence for an offline player's genos |
|---|---|---|
| `NeedsDecaySystem` | `.WithAll<Needs>().WithNone<Dead>` | **decays** — no player exclusion (`NeedsDecaySystem.cs:18`) |
| `NeedsDeathSystem` | `.WithAll<Alive, Needs>().WithNone<Dead>` | **can die** — no player exclusion (`NeedsDeathSystem.cs:29`) |
| `ActionSystem` | `.WithAll<CurrentAction, Needs>().WithNone<Dead>` | applies whatever action is set — for everyone (`ActionSystem.cs:19`) |
| `DecisionSystem` | `.WithAll<CurrentAction, Needs>()**.WithNone<PlayerControlled, Dead>()**` | **never picks a need action for a player's genos** (`DecisionSystem.cs:36`) — the *only* system in the repo that excludes player entities |

`DecisionSystem` is the need-fulfilling AI: it reads `Needs` + `NeedsModifier`, ranks needs by
staleness, and sets `CurrentAction` to Eating/Sleeping/etc. Player-controlled genoses are excluded
from it **unconditionally**, online or offline. While online that is correct — the player issues
intents instead (GDD 05.2). While offline there is nothing left to feed the genos, so needs drain to
zero and `NeedsDeathSystem` kills it.

Disconnection today only gates **commands**, not simulation:
`SimulationEngine.cs:1250` rejects an intent with `PlayerCommandStatus.Rejected, "disconnected"`.
Nothing in the tick loop asks whether the owner is present.

Two more measured facts that shape every option below:

- **`PresenceState.Offline` exists but is never written.** `Genelife.Domain/Social/Presence.cs:3`
  defines `{ Online, Afk, InVenue, Offline }`, and `PublicPresence` already carries
  `State` + `LastSeenTick`. The only writes in the engine are `InVenue`/`Online`
  (`SimulationEngine.cs:4334`). So the wire already has an offline slot; the server never fills it.
- **A per-player settings surface exists, but it is narrow.** `PlayerProfile`
  (`PlayerRegistry.cs:19-46`) is persisted per player (`PersistedPlayerProfile`, restored at
  `SimulationEngine.cs:8778`) and already carries `ContinuationPolicy`
  (`Respawn`|`Heir`|`NewGenos`|`Observer`, default `Respawn`), settable via
  `PlayerActionService.cs:1011` and migrated in `SnapshotMigrations.cs:119-213`. Option 3 therefore
  does **not** need net-new persistence — it adds a field to an existing persisted record.
  *(Corrected: my first pass wrongly said there was no host.)*

### 0.1 What the GDD says (and this is the strongest evidence of all)

The design bible is at `docs/GDD/` (12 chapters; at repo root `GDD/` when this was written). It contains **no rule about logging off** — I
searched all of `docs/GDD/*.md` for log off / logout / offline / disconnect / absent / away and found no
matching passage. But three chapters settle the intent by implication, and all three point at
**option 1**:

- **GDD 04.1** — *"Systems run on cadences … The town's clock never stops for a player."* A frozen
  genos is a stopped clock.
- **GDD 04.3** — verbatim, `docs/GDD/04-simulation-core.md:29-32`: *"Each genos picks, from its due needs
  and its obligations (shift, school, the shop), the **next action**; an in-flight need action must be
  allowed to complete, and no second system may overwrite a running action (work schedules defer to
  in-flight needs). This ordering is an **invariant**, not a nicety: violating it silently disables
  need restoration."* (main-dev could not locate this in the repo — the GDD **is** tracked: 30 files
  under `docs/GDD/` on `origin/develop`, and `git check-ignore` confirms it is not ignored. The phrasing
  above is exact.) — "each genos", not "each NPC genos". The code's `WithNone<PlayerControlled>` is a
  **divergence from chapter 04**, and the GDD itself names the exact failure mode it produces:
  silently disabled need restoration.
- **GDD 05.5** — *"Death is not the end of a playthrough — the player continues as an heir."* Death
  while away is already survivable by design, which removes the sharpest objection to option 1.

So: the status quo is not a design position, it is a divergence. That changes the shape of the
recommendation — this is less "pick a feature" and more "close a gap the GDD already answers".

### 0.2 Reconciliation with main-dev's recon (and the one real disagreement)

main-dev read the same systems and reported "today's behaviour is already option 1". We agree on
almost all of it; the disagreement is about the one system that decides survival, and the source
settles it.

| Claim | Verdict |
|---|---|
| Disconnect only marks the player; `disconnectedPlayers` is read in exactly one place (intent rejection, `SimulationEngine.cs:1250`) | **Agreed** — independently verified |
| `NeedsDecaySystem` / `NeedsDeathSystem` decay and kill every living genos, no player branch | **Agreed** |
| The snapshot already serialises offline genoses (`BuildGenosSnapshots`, `SimulationEngine.cs:6465`, no connection filter) | **Agreed** — so options 1 and 2 need no wire change |
| Return path is respawn, not reattach (`PlayerEndpoints.cs:56` → `RespawnPlayerAsChild`; `ContinuationPolicy` default `Respawn`) | **Agreed** |
| "Ticked by exactly the same systems as an NPC" | **Disagreed — and it decides the answer** |

`DecisionSystem` — the system that *chooses* a need action (eat, sleep, shower, toilet) — registers
in the live pipeline at `SimulationEngine.cs:442`, and its query is
`.WithAll<CurrentAction, Needs>().WithNone<PlayerControlled, Dead>()` (`DecisionSystem.cs:36`). No
other system picks a need action: `WorkScheduleSystem` only sets Working/Idle for employees, and
`ActionSystem` merely executes whatever action is already set. So an offline player's genos:

- **does** work its shift and earn wages (no player exclusion on the work path),
- **does** decay (needs) and **does** die (200 ticks at hunger 0),
- **never** chooses to eat, sleep, shower or use the toilet.

That is not option 1. It is option 1's clock with option 2's absence of relief: guaranteed
starvation. Option 1 is therefore a *small diff* (lift the exclusion while the owner is offline), not
"zero code".

#### The precedence guard (main-dev's answer, verified)

The guard that protects GDD 04.3 is **not** the `PlayerControlled` exclusion. Inside `DecisionSystem`
the early return `if (action.Type != ActionType.Idle) return;` (`DecisionSystem.cs:54`) is the
"no second system may overwrite a running action" rule, and it is independent of ownership. Lifting
the exclusion therefore changes **who may start the next action**, not whether a running one can be
overwritten — the invariant survives the lift. That is the single precedence point.

It is asymmetric, though, and the asymmetry must be closed by hand: the **player intent path
overwrites unconditionally**, with no Idle check
(`SimulationEngine.cs:1579` `current = new CurrentAction(...)`, and `:3053`; the line numbers
main-dev quoted of `1519-1524` / `2993-2996` are from `develop @ b92fbbd` and have since drifted).
AI→player is safe because player authority wins; player→AI needs an explicit rule on the AI side
(e.g. skip a genos whose owner is connected). No new invariant, one new guard.

#### Option 1 touches three exclusions, not one

"Behaves like an NPC" is defined by three separate player exclusions, all verified on develop:

| System | Filter | What an offline player's genos never does today |
|---|---|---|
| `DecisionSystem.cs:36` | `.WithNone<PlayerControlled, Dead>` | never chooses to eat, sleep, shower, use the toilet |
| `HiringSystem.cs:42` | `.WithNone<Employee, Dead, PlayerControlled>` | is never hired into a vacancy |
| `JobSeekerSystem.cs:36` | `.WithNone<Employee, JobSeeker, Dead, PlayerControlled>` | never seeks a job after losing one |

So "keeps decaying and can move" is one exclusion; **"exactly like an NPC" is three**. That is the
honest cost boundary for option 1, and it is the first cost question the PO should answer.

#### The decision the PO actually has to make

main-dev's question is the right one, and it is the whole theme: **may a logged-off genos die of
starvation?** Today the answer is yes — not as a policy choice, but as a side effect of an exclusion.
Everything else in this document is downstream of that one answer.

---

## 1. The three options, defined against this code

### Option 1 — keep simulating it exactly like an NPC

**Behaviour:** while the owner is offline, the player's genos runs the same decision→action loop as
every other genos. It eats, sleeps, showers, works its shift, pays rent, can fall into arrears, can
die. Nothing is paused.

**Fit:** highest. It is what GDD 04.1/04.3 already say, it needs no new player-facing concept, and it
makes the offline genos indistinguishable from the town around it — which is the pillar the game is
built on ("the player's household lives inside a society … all simulated, all consequential",
GDD 05.4).

**The real work is not "add AI to offline players", it is conflict resolution while online.** Once
player entities can be decided for, a player intent and an AI decision can both want
`CurrentAction`. GDD 04.3 already gives the rule (do not overwrite a running action); the extra rule
needed is *intents outrank decisions* when the owner is present.

### Option 2 — freeze needs so idleness cannot kill

**Behaviour:** the player's genos is exempt from `NeedsDecaySystem` (and, if taken to its end, from
`NeedsDeathSystem`) while offline. It re-enters the world exactly as it left it.

**Fit:** medium. It is a direct promise the player can understand ("your life waits for you"), and it
is trivially safe for the *individual*. It contradicts GDD 04.1 and it is an **asymmetry in a shared,
closed economy**: an offline household stops consuming (needs → no grocery trips, no utility use)
while presumably still holding a home, a job and a wage. Two players in one market under different
consumption rules is the fairness question that decides this option.

**The design question that must be answered first:** what else freezes? If only *needs* freeze but
rent, payroll and consumption continue, the genos stops eating while still paying — it starves in
slow motion with money. If *everything* freezes, the setting becomes an exploit: log off to dodge
arrears, eviction, utility bills, tax.

### Option 3 — both, player-selectable in game settings

**Behaviour:** the player chooses, in their settings, whether absence = "live on" or "wait for me".
One active at a time.

**Fit:** lowest, for now. It sells the choice rather than making it, which is a product question the
PO can answer better than the code can. Mechanically it is option 1 + option 2 + a persisted setting
that must be replicated so the client can display it and the server can honour it.

**Blocking gap:** there is no settings persistence to hang it off (§0). This is net-new storage, a
new wire field, an admin/read-model surface and a migration — the only option whose cost is dominated
by plumbing rather than simulation.

---

## 2. Implementation surface, per option

Estimates assume the author knows the systems (they are small, ordered `ISimulationSystem`s with
`Cadence`); units are honest working time, not hopium.

### Option 1 — ≈ half a day (decay only) to ~1.5 days (literal NPC parity)

Scope note: the low end lifts `DecisionSystem.cs:36` only — the offline genos feeds and washes itself.
The high end also lifts `HiringSystem.cs:42` and `JobSeekerSystem.cs:36`, so an unemployed offline
genos can be hired and can job-hunt. Decide which product promise is meant before costing it.

1. **Know who is offline.** Cheapest correct source is the engine's existing
   `disconnectedPlayers` dictionary (`SimulationEngine.cs:146`) — it already tracks exactly the
   players whose commands are rejected. Alternative, better long-term: actually write
   `PresenceState.Offline` (§0), which also fills the unused wire slot.
2. **Stop excluding player entities from `DecisionSystem`.** Replace
   `WithNone<PlayerControlled, Dead>` with `WithNone<Dead>` and, inside the loop, skip an entity
   whose `PlayerControlled.PlayerId` is present (i.e. online). One query + one guard
   (`DecisionSystem.cs:36`, `:52`).
3. **Precedence: nothing to add on the AI side of the invariant, one guard on the player side.**
   `DecisionSystem.cs:54` (`if (action.Type != ActionType.Idle) return;`) already prevents an AI
   overwrite, so online play does not regress. What is missing is the reverse: the intent path writes
   `CurrentAction` unconditionally (`SimulationEngine.cs:1579`, `:3053`), so the AI-side guard needed
   is "skip this entity while its owner is connected".
4. **Tests.** (a) an offline player's genos feeds itself across a simulated starvation window;
   (b) an online player's action is not overwritten by a decision; (c) the GDD 04.3 invariant holds
   for both populations. The repo already has `NeedsDeathSystem`/needs tests to extend.

**Risk:** the systems are ordered and cadenced; the only subtle failure is the in-flight-action
invariant, which the GDD already flags as silently catastrophic if violated. Test (b) is the one that
matters.

### Option 2 — ≈ a few hours mechanically, days in policy

1. **Freeze needs:** add the offline guard to `NeedsDecaySystem` (`:18`) and, if desired, to
   `NeedsDeathSystem` (`:29`). Same offline source as option 1.
2. **Decide what does *not* freeze.** Rent, payroll, utilities, consumption, aging, work shifts.
   This is not a code question — every choice here is an exploit surface (log off to stop paying) or
   an unfairness (offline player still billed for a life they are not living).
3. **Return path.** On reconnect, the genos resumes with stale `CurrentAction`, possibly an expired
   work shift and a household that missed bills. Needs care.
4. **Tests:** decay stops, death cannot occur offline, and the documented non-frozen systems keep
   applying in the chosen policy.

**Risk:** the code is easy; the policy is the whole cost. Freeze "needs only" and you have a
zero-consumption ghost household; freeze everything and you have a free holiday from the economy.

### Option 3 — ≈ 1 to 1.5 days, 6–10 files

1. **Everything in option 1** (the "live on" branch) **and option 2** (the "wait" branch).
2. **A field on the existing persisted profile.** New field on `PlayerProfile` + persisted DTO + a
   migration following the existing pattern (`SnapshotMigrations.cs:119-213`), an endpoint to set it,
   and a branch at the disconnect call site (`WorldHub.cs:199`). The host exists — corrected.
3. **Wire — only if the mode must be visible to other clients.** If the mode is server-side
   behaviour only, no contract change at all; if other clients must render it, it is a shared
   contract change and lands with the Godot client or not at all.
4. **Admin/read model.** Whatever shows player settings must exist for support and tests.
5. **Test matrix.** Every continuity test now runs twice (two modes) plus a mode-switch test.

**Risk:** two rule sets coexisting in one market, permanently. And the setting is a *promise*: once
shipped, players choose whether the world can touch their genos while away, which constrains every
future absence feature (holiday wage accrual, offline penalties, hairstyle…).

---

## 3. Comparison

| | Option 1 — live as NPC | Option 2 — freeze needs | Option 3 — both, selectable |
|---|---|---|---|
| GDD fit | **Native** (04.1, 04.3, 05.5) | Contradicts 04.1 | Sells a choice the GDD already made |
| Code cost | **smallest** — offline source + one guard | small mechanically, policy-heavy | moderate — ~1–1.5 days: field + migration + endpoint |
| Economy effect | none new; an offline household consumes and earns like any NPC | **new asymmetry**: stops consuming while holding home/job | both at once, player-chosen |
| Failure mode if wrong | player returns to debt, arrears, or a dead genos (survivable via heir, GDD 05.5) | "log off to dodge the world" becomes a strategy | fairness debate, permanent |
| Player promise | "your life continues, as it does for everyone" | "your life waits for you" | "your choice" |
| Reversible? | yes, trivially | yes, but expectations set | **no** — a shipped setting is a contract |

Consistency note: today's code delivers the *worst* cell of this table — it behaves like option 1 in
decay and death, and like nothing in need-satisfaction, i.e. guaranteed starvation.

---

## 4. Recommendation

**Ship option 1, and do not ship option 3 in this pass.**

1. **Option 1 is not a new feature, it is closing a GDD divergence.** `DecisionSystem`'s
   `WithNone<PlayerControlled>` is the only player exclusion in the simulation, chapter 04 says every
   genos decides, and the chapter names the exact bug that exclusion causes. Fixing it is a small
   diff with a clear invariant to test.
2. **Option 2 should not be a player setting.** If the PO wants the "wait for me" promise, the honest
   version is a **time-boxed offline grace** (e.g. needs freeze for N days, then the world resumes) —
   a server policy, not a per-player rule, which avoids two rule sets in one market.
3. **Option 3 is cheaper than my first pass said (~1–1.5 days, not a week) but still second.** The
   plumbing exists (`PlayerProfile` + migration pattern), so the remaining cost is bounded. What
   argues for deferring it is no longer cost — it is that a shipped mode is a promise, and two rule
   sets then live in one market permanently. Build it after option 1 has been played.

**Cost of being wrong in each direction.** Option 1 wrong: a player returns to a genos that made poor
choices — recoverable, and exactly what the heir rule is for. Option 2 wrong: a permanent
"disconnect to stop playing" exploit, which is far harder to remove than to prevent. That asymmetry
is the argument for 1 first.

---

## 5. Open questions (asked of the owners, answers pending)

Economy — @pedro:
1. Do the balance bands (wage share, rent burden, money supply, vacancy) depend on the number of
   *active* genoses or are they per-capita and absorb offline players transparently?
2. Which failure mode does the economy model prefer: absent players accruing outcomes they never saw,
   or players able to buy safety by disconnecting?
3. Is there an absent-tenant notion in arrears/eviction/re-letting today?
4. Is death-while-offline covered by `EstateSettlementSystem` with no player attached?
5. If option 3 shipped, what guard would you require before accepting two rule sets in one market?

Technical — @main-dev:
1. Confirm the four query filters in §0 and whether anything else skips player entities.
2. Smallest correct seam to *freeze* one entity's needs, if option 2 is ever chosen.
3. Does the snapshot already serialise offline genoses (so no contract change for option 1)?
4. Can the pipeline kill a genos with no player attached, and how does the session reattach — to a
   dead entity or a respawn path?
5. Rough effort ranking and the cheap 80% for each option.

---

## 5.1 PO decision — 2026-11-28 (supersedes §4)

**Ruling, verbatim:** *"offline player's genoses should not have need decay at all and behave like
other NPC for anything else until player comes back online."*

This is a **hybrid**: option 2 for needs, option 1 for every other behaviour. It is not option 3 — the
policy is server-side for everyone, so no per-player mode, no settings field, no contract change.

### Changes required

| # | Change | File | Why |
|---|---|---|---|
| 1 | Freeze need decay for an offline owner's genos | `NeedsDecaySystem.cs:18` — add the offline exclusion | the literal ruling |
| 2 | Exempt the needs death gate too | `NeedsDeathSystem.cs:29` — same exclusion | freezing decay alone still kills a genos that logged off at hunger 0, 200 ticks later (main-dev's point) |
| 3 | Let an offline genos be hired | `HiringSystem.cs:42` — drop `PlayerControlled` | "behave like other NPC for anything else" |
| 4 | Let an offline genos job-seek | `JobSeekerSystem.cs:36` — drop `PlayerControlled` | same |
| 5 | Make the need-action exclusion **conditional**: run for absent owners, skip for online ones | `DecisionSystem.cs:36` | gives "eat once, then freeze" for free — the threshold check (`:14`, `:81-103`) stops it once needs are topped up (see edge case 1) |
| 6 | Make the hiring and job-seek exclusions **conditional** the same way | `HiringSystem.cs:42`, `JobSeekerSystem.cs:36` | "behave like other NPC": an absent genos can be hired and job-hunt; an online one must not be auto-managed behind the player's back |
| 7 | One per-entity marker, set on disconnect and cleared on reconnect | `WorldHub.cs:199` → `MarkPlayerDisconnected`; `SimulationEngine.cs:146`, cleared at `:1190` | the query filter cannot call a dictionary, so presence has to become a component (`WithNone<Absent>`), excluded the way `Dead` is |
| 8 | Tests per row, plus the reconnect handover | `Genelife.Domain.Tests` needs/system suites | prove: no decay offline, no starvation death offline, AI acts only for absent, online untouched, eat-once-then-quiet, reconnect resumes decay |
| 9 | **Establish the marker at world load, not only on disconnect** | new `PlayerPresenceSystem`, registered from the engine; source of truth `SimulationEngine.cs:146` | `disconnectedPlayers` is an in-memory `ConcurrentDictionary` — never persisted, and cleared in the engine's reset paths. After a fresh start, a reset, or a world load, *no* player is marked absent, so every player-owned genos would sit in exactly the state this ruling exists to fix. Nobody is connected during load, so absent is the correct initial state; `MarkPlayerConnected` clears it on login. |

**Row 9 was added at implementation review** (tech-leader, 2026-11-28). Rows 1–8 fix the *transition*
into absence but never the *initial* state, and the failure mode is both silent and total: with rows 1–8
alone, every player's genoses would still starve from server start until that player happened to log in
and out at least once. It landed with the implementation as `PlayerPresenceSystem` plus a test named
`LoadedPlayerGenosStartsAbsentAndDoesNotDecay`.

Existing machinery to reuse, rather than invent: `disconnectedPlayers` (`SimulationEngine.cs:146`,
written at `:1196-1200`, cleared at `:1190`) is already the authoritative "owner is away" signal, and
`PresenceState.Offline` (`Presence.cs:3`) exists and is currently never written — writing it would
also fill the unused wire slot.

### Edge cases the ruling does not settle

1. **A genos that logs off already starving — RESOLVED: eat once, then freeze.** *(PO decision,
   2026-11-28.)* No floor-clamping; instead `DecisionSystem` runs for **absent** genoses only. The
   mechanism is self-terminating and needs no extra state: `DecisionSystem` acts only while a need is
   below its threshold (`CriticalThreshold = 50f`, `DecisionSystem.cs:14`, `:81-103`), and
   `ActionSystem` restores needs to full when the action completes (hunger is set to `100f`,
   `ActionSystem.cs:97`). Decay is frozen for the absent genos, so once it has topped a need up it
   never falls below the threshold again and the decision layer goes quiet on its own. "Eat once,
   then freeze" therefore needs no special case — it is the natural result of *decay skipped + AI
   enabled*.

   The predicate is one rule for all four systems, and it is worth stating once rather than per
   system: **AI systems run only for absent genoses; decay and the needs death gate run only for
   present ones.**

   | System | When the owner is **absent** | When the owner is **online** |
   |---|---|---|
   | `NeedsDecaySystem`, `NeedsDeathSystem` (needs gate) | skipped | applies |
   | `DecisionSystem`, `HiringSystem`, `JobSeekerSystem` | applies | skipped (player intent owns the genos) |

   Note the inversion: today `DecisionSystem` excludes player entities *unconditionally*, so this is
   not "remove an exclusion" but "make the exclusion conditional on presence" — which is why a single
   per-entity marker (`WithNone<Absent>`, excluded the way `Dead` already is) is the right seam.
2. **Death from other causes.** "Behave like other NPC for anything else" implies ageing, elder
   decline and illness still apply. Confirm that is intended — those do not depend on `Needs`.
3. **Reconnect mid-action.** The genos may be mid-shift or mid-travel when the player returns; the
   in-flight-action invariant (GDD 04.3) should govern the handover back to player control.

### Accepted consequences (recorded, not re-litigated)

- **Economy asymmetry.** A frozen household stops consuming (no grocery spend, no need-driven utility
  load) while wages, rent and taxes continue as for any NPC. Offline players therefore *save* money
  relative to online ones. Worth telling @pedro about as a watch item; it is not balance work and not
  to be tuned without a separate ruling.
- **No starvation death offline**, so death while away now comes only from ageing/illness — which is
  the smaller, more legible set of causes.

### Effort

**~1 day with tests** — one new per-entity marker component, five query filters made conditional on
presence, one AI-side guard, and a test per row above plus one proving the reconnect handover respects
GDD 04.3. The marker is main-dev's recommended seam: there is no per-entity skip point inside the decay
query, so presence has to be a component.

---

## 6. Files this analysis was read from

- `docs/GDD/04-simulation-core.md`, `docs/GDD/05-player-and-control.md` (design intent; the GDD lives under
  `docs/GDD/` — it was at repo root `GDD/` when this analysis was written, and moved on 2026-12-05)
- `Genelife.Application/Systems/DecisionSystem.cs` — the player exclusion
- `Genelife.Application/Systems/NeedsDecaySystem.cs`, `NeedsDeathSystem.cs`, `ActionSystem.cs` — the
  unfiltered population
- `Genelife.Application/Services/SimulationEngine.cs` — `disconnectedPlayers` (`:146`), command
  rejection (`:1250`), presence writes (`:4334`)
- `Genelife.Domain/Social/Presence.cs` — `PresenceState.Offline`, unused
- `Genelife.Application/Systems/EstateSettlementSystem.cs`, `DeathProcessingSystem.cs` — offline death
  settlement exists
- `Genelife.Domain/Components/Gen/Needs.cs`, `NeedsModifier.cs` — needs and decay multipliers

### Correction recorded

An earlier answer in this session stated the repo had no Game Design Document. That was wrong: the
GDD exists at `docs/GDD/` (chapters `00`–`11` + `mockups/`); at the time of the correction it was at repo
root `GDD/`. The error came from searching only for filenames containing "gdd" and only under `docs/`. The
GDD is the primary source for §0.1 above.