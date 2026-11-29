# Track 02 — Genos surface

**Outcome:** genoses are visible on the map, selectable, and inspectable in a genos sheet that
reads live data. This is the client's reason to exist — a world you can look at but not read is
a screensaver.

## Scope

1. **Render genoses on the map.** The replication already delivers entities in the same batch
   as chunks (`entity list rides the same batch` is asserted in the protocol selftest). Draw
   them, at a density that survives 32 players' worth of entities, and gate the draw behind the
   viewport rect the client already computes.
2. **Selection.** Click or keyboard-select a genos; the selection survives a pan and is cleared
   by clicking empty ground. The browser client has this (`input/building-selection.ts`) and is
   the reference for the interaction, not for the code.
3. **The genos sheet.** Identity, household, home and workplace (the server already exposes
   these — card `t_15b9187e`), composition, and status. AC-5 applies: **no string in a visible
   genos sheet may originate from a server prose field.** Cause lines are structured reasons.
4. **Live occupancy.** A genos' home/work building is known server-side; show it rather than
   deriving it client-side.

## Standing UI rulings (do not re-litigate)

- A list-style panel shows **at most 5 entries**, then a `+N more` line. 5 is the PO's number.
- The frame contract is **1920x1080** (AC-3).

## Acceptance

- Genoses render at 32000x32000 with `degraded=0` and without a per-frame allocation spike.
- Selecting a genos shows a sheet whose values match a direct API read for that entity.
- A grep-style assertion enumerates the visible genos-sheet strings and proves none comes from
  a DTO prose field (this is AC-5; it exists in the spec's test mapping — wire it).
- The 5-entry cap holds on every list panel, asserted rather than eyeballed.

## Depends on

Track 01 (there must be one app to render into).
