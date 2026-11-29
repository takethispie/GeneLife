# Track 05 — Building interiors

**Outcome:** a player can enter a building and see its interior, using the architecture the
research already settled.

## Scope

1. Read `docs/research/building-interiors/` first — the architecture options, the client
   implications, and the decision about which client owns interiors. **Do not re-derive it.**
   If the research leaves a genuine open question, raise it as a question rather than
   guessing.
2. Implement the entry/exit transition and the interior display the research specifies.
3. Keep the map world and the interior view in the same rendering path where the research says
   to; do not build a second scene stack that duplicates the protocol layer.

## Acceptance

- Entering and leaving a building is reversible and does not lose the map's chunk cache or
  re-fetch the manifest.
- The interior's data comes from the same replication path as the map; a second transport is a
  design failure, not an optimisation.
- The research's open questions are either answered in the PR or listed as open.

## Depends on

Track 01. Interacts with track 02 (selection) — the selection model must survive a transition.
