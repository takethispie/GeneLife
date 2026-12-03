# Archive — superseded research

Documents kept for history. **Do not edit these, and do not treat them as current.** Each folder or file
here was superseded by a later decision; where they still describe the code accurately, they describe
code that has since been superseded too.

## Why these are here

The first world-generation study (six streams + architecture) assumed the map is **regenerated from a
seed and never stored**. The PO has since confirmed that "the map can be modified" means **terrain**, not
only buildings, which makes the tile grid state. That invalidates the central premise of the study below:
a seeded map has nowhere to put a hole somebody dug.

## Superseded by

| Live document | Replaces |
|---|---|
| [`docs/research/grid-map-mutation.md`](../research/grid-map-mutation.md) | `world-generation/` — the pass pipeline, zoning argmax, road hierarchy and colour study are all still useful *as generator design*, but the storage/determinism conclusions (`map never stored`, `seed + spec is the save`) are replaced by base ⊕ journal ⊕ baked chunks |
| `docs/research/grid-map-mutation.md` §7 | `world-scale-migration-32000.md` — migration policy is now per pass, and terrain from two generator versions may coexist |
| `docs/research/grid-map-mutation.md` §3 | `terrain-manifest.*` — the manifest remains a correct description of the *current* chunk protocol; it is archived because the layout it describes (global `y*W + x` indexing) is what the new design replaces with chunk-local addressing |

## Contents

| Path | What it was |
|---|---|
| `world-generation/` | The six-stream study (≈37,700 words) plus `00-architecture.md` and the integration `README.md` |
| `world-generation-water-render/` | Bank smoothing research with before/after renders |
| `road-network-zoning.md` (+ 3 PNGs) | Road hierarchy, widths, junction invariants, geometry ownership |
| `world-pathing-decision.md` | Pathing decision |
| `world-scale-migration-32000.md` | The 32,000-tile world migration |
| `building-sizing-and-world-scale.md` | Building footprints against world scale |
| `terrain-manifest.*` | Chunk protocol and terrain manifest description |

## Still live, deliberately not archived

- `docs/research/building-interiors/`, `godot-client-decision.md`, `kanban-mcp-options.md`,
  `post-perf-feature-evolution.md`, `v6-*`, `v7-*`, `evidence/`, `tools/` — unrelated to the map store.
- `population-*`, `initial-population-distribution.md`, `gameplay-continuity-on-logout.md` — simulation
  behaviour, independent of how the grid is stored.
