# Track 04 — Interaction models

**Outcome:** the five interaction models committed in `docs/godot-ui-spec.md` §7 behave as
described, in the assembled client, and refusals are reasons rather than booleans.

## Scope

1. Implement the five models from UI spec §7. They are already specified — this track is
   implementation and evidence, not design.
2. **AC-4b — refusal is a reason, not a boolean.** A refused action returns a structured cause
   the client renders in the player's language. A dial whose set does not match the catalogue
   response is a bug, not a fallback.
3. **AC-5 enforcement** on any new surface that shows causes: no visible string may originate
   from a server prose field.
4. Keep the interaction model consistent with track 01's camera model and the browser client's
   behaviour, or say in the PR why it diverges.

## Acceptance

- Each of the five models has one acceptance line naming where it is asserted, not described.
- A refused action, forced in a test, renders a cause and not a blank or a generic error.
- No visible string traces to a server prose field (extend the AC-5 assertion to the new
  surfaces).

## Depends on

Tracks 01–03.
