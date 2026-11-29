# Track 03 — Live HUD

**Outcome:** the HUD skeleton stops being a skeleton. Every panel that is drawn is fed by real
data from the running server, and the criteria that are already MET stay MET.

## Scope

1. **Day ribbon.** The day/time surface reads the server's clock and advances with the tick,
   with the layers the GDD §7 specifies.
2. **Money and household panels.** `MoneyBudget`, `MoneyWage`, the household caption — fed from
   the read models the server already exposes, not from client-side arithmetic.
3. **Bell and clock.** The notification surface shows structured events, not prose (same rule
   as AC-5 for cause lines).
4. **Absence is a state.** A panel that has no data says why (loading, refused, stale) rather
   than rendering a plausible zero. This is AC-4b's principle applied to every panel.

## Non-negotiable

- **AC-1/2/3/6 must remain MET.** `--verify-hud` stays 60/60. Layout is adriano's; this track
  feeds it data and does not redesign it.
- The **5-entry + `+N more`** rule applies to every list surface here too.
- No panel computes a value the server already publishes. If a number is wrong, it must be
  wrong in one place.

## Acceptance

- Every visible panel traces to a named server field or endpoint, listed in the PR.
- A panel with no data renders an explicit empty/refused/stale state, asserted in the gate.
- `--verify-hud` 60/60 with the live data bound.
- Stale data (`asOfTick` behind) shows the re-request state, not a guessed list (AC-4b).

## Depends on

Track 01. Track 02 is parallel work over the same wire format.
