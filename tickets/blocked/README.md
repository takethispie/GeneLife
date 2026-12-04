# Blocked tickets (retired from the kanban)

The team's Hermes kanban board (`genelife`) was retired on 2026-12-04. Cards that were **blocked**
when the board was removed were exported here, unchanged, so their bodies and comment trails survive.

Convention:

- One file per ticket, named `<card-id>-<slug>.md`. The id is kept verbatim so older references
  (`t_xxxxxxxx`) can still be found with a search.
- The body is the card as it stood; the 'Trail' section is its comment history, oldest first.
- Nothing here is dispatched, scheduled or auto-merged. A blocked ticket is read when someone picks
  it up deliberately, and the file is the record of what was decided at the time.

## Contents

| ticket | owner | why it was blocked |
|---|---|---|
| `t_3317cc46` | tech-leader | worldgen epic tracker — a parent, never runnable on its own |
| `t_28d79934` | main-dev | parked perf work (ChunkTerrain.Dominant O(1) path) |
| `t_3b57485b` | tech-leader | review-gate hardening: identity inheritance — needs operator hands, not a worker |

Done cards were not exported: their outcome lives in the merged PRs and the docs they produced.
