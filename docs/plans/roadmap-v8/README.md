# Roadmap V8 — Desktop client (Godot 4.7 / C#)

**Status:** draft for PO review (2026-11-29). No card is dispatched from this document until
the PO accepts it. The single exception is the P1 assembly defect, which the PO hit directly
while trying to use the client, and which is already on the board.

**Scope:** the native desktop client in `GeneLife.Desktop` (Godot 4.7 + C#, C#-only) reaching
parity with the **game surface** of the browser client, and becoming the game client.

**This roadmap reverses a standing direction.** V2, V3 and V5 each say some form of "no
Godot/native client — the browser client remains the game client". Those statements stand as
delivered history and must not be rewritten. V8 is the first roadmap that goes the other way,
and it does so deliberately.

**Not in scope:** the admin/operator plane (stays a web app), the server simulation (V6/V7),
economy and balance (V7), and any client-authoritative simulation.

## Why the client, and why now

The simulation reached its world-scale milestone — 32000x32000 at the time of that work — and held
a steady 20 Hz at ~1.3 ms mean tick with zero dropped ticks. *(CORRECTION 2026-11-30: the PO has
since halved the product extent to 16000x16000; the figures quoted here were measured at 32000x32000.)*
That work was only ever reviewable through the web client.
The desktop client exists to be the *rendered* client — a real engine, real frame pacing and
a real camera over the same replicated world — and its protocol layer is already done and
passing 40 self-checks against a live server.

The gap is not architectural. It is surface: the client is not yet assembled into one app,
draws no genoses, and feeds its HUD no live data.

## What already exists — do NOT rebuild any of it

| area | state | evidence |
|---|---|---|
| chunk protocol, RLE, cache | delivered | `scripts/Map/*`, `MapProtocolSelfTest` 40/40 against a live 32000 server |
| world extent from manifest | delivered | client rendered 32000x32000 at delivery, `degraded=0`, spec hash matches |
| HUD skeleton + tokens | delivered | `docs/godot-ui-spec.md`, `--verify-hud` 60/60 |
| AC-1 fonts / AC-2 scale / AC-3 frame / AC-6 contrast | **MET** | gate assertions + evidence screenshots |
| CI (build, import, gate, boot) | delivered | `.github/workflows/desktop-ci.yml`, two required checks |
| lander + completion gate for this repo | delivered | auto-lander, develop-guard |
| server-side occupancy data (workplace/home building) | delivered | card `t_15b9187e` |
| building-interiors research | delivered | `docs/research/building-interiors/` |

## Tracks

Depth follows the work. The spine carries full step documents; the mechanical and surface
tracks carry a summary plus, where the feature is player-facing, a `business/` note.

| # | track | scope | depth |
|---|---|---|---|
| 01 | assembly & interaction spine | one runnable client, camera/input model, the client gate | full `tech/` steps |
| 02 | genos surface | render genoses, selection, the genos sheet (AC-5) | summary + business |
| 03 | live HUD | panels fed by real data, preserving AC-1/2/3/6 | summary + business |
| 04 | interaction models | the five models from the UI spec §7, AC-4b refusal-as-reason | summary |
| 05 | interiors | entering and displaying building interiors | summary |

## Phases and estimates

Estimates are ENGINEERING weeks of focused work, not calendar dates — they move with how many
agents are on the track.

| phase | content | est. | exit criterion |
|---|---|---|---|
| P1 | track 01 | days | `godot --path .` opens a client with a visible HUD and a camera that pans and zooms |
| P2 | tracks 02, 03 | ~1 week | genoses render and select; the HUD reads live data |
| P3 | tracks 04, 05 | 1–2 weeks | the five interaction models behave as the spec says; interiors open |
| — | **total** | **~3–5 weeks** | — |

**Basis, stated so it can be challenged:** the web client is 16,120 hand-written source LOC
across 118 files (plus 1,958 test LOC) covering 11 capability areas; the Godot client is
3,239 LOC across 21 files covering the protocol, cache and HUD skeleton. The foundation is
disproportionately finished — the expensive part (replication, protocol, gate, CI) is done —
so the remaining work is surface, which is why the total is weeks rather than months. This
sizing has NOT been validated area-by-area against all 11 web capability areas; P2/P3 are the
softer numbers.

## Dependencies: V7, and what can run alongside

Checked against `roadmap-v7/` on 2026-11-29. **There is no hard blocker** — tracks 01 and 02 need
nothing from V7, which is why the assembly card was safe to release the day it was written. The
couplings are contracts to agree, not gates to wait on.

**Settle the shape first, then build in parallel**
- **V8 track 03 (live HUD) needs V7 track 03's staleness contract.** V7-T3's read-model staleness
  guards define what a stale read model looks like server-side; V8-T3's "absence is a state" and
  AC-4b (a stale `asOfTick` renders the re-request state) are the client half of that same contract.
  Do not invent a second definition of stale.
- **V8 track 04 (interaction models) should follow V7 track 02's command pattern.** V7-T2 moves the
  legacy admin endpoints to `202 Accepted` + `/api/commands/{id}`. V8's player actions are
  server-authoritative commands and should use that shape rather than inventing a third.

**Independent — these run in parallel with V7 with no coordination**
- V8 tracks 01 (assembly) and 02 (genos surface) depend on **nothing** in V7; the occupancy data
  V8-T2 needs is already delivered (`t_15b9187e`).
- V8 track 05 (interiors) has no V7 touchpoint at all.
- **V7 track 01 (economic closure) is NOT a dependency.** V8 displays the economy and never computes
  it, so a moving band cannot break the client — but rebalancing will churn HUD evidence screenshots,
  so do not freeze them against a band that is mid-rebalance.

**Corrections V7 needed first (done 2026-11-29)**
V7's README claimed "another performance roadmap would be inventing work", and its STATUS declared
p95 sufficient with the tail deliberately unbudgeted. Both were stale after the PO reversed the perf
freeze and after the 32000 extent showed that single enormous ticks were what actually dropped ticks.
Corrected in place, with the amendment recorded in V7's STATUS rather than silently rewritten.

## What is NOT a choice

- **C#/desktop-only.** Settled on card `t_3d56491e`. No GDScript rewrite, no web build.
- **The server stays authoritative.** No client-side simulation, no optimistic movement.
- **`GeneLife.Desktop` is private** — GitHub-side branch protection is impossible on this
  plan, so the auto-lander and `develop-guard` are the enforcement. Never public.
- **The HUD acceptance criteria are locked** (AC-1..AC-6 in `docs/godot-ui-spec.md`).
- **Frame contract 1920x1080** (AC-3) and the **5-entry list cap with `+N more`** — both PO
  rulings, both already in the spec.
- **All PRs target `develop`.** `master` is the PO's alone.

## Rejected

- Replicating the **admin/operator client** in the engine. It is a separate web app (four
  playwright configs) and belongs on the web.
- A **big-bang client rewrite**. The protocol and cache are delivered and gated; V8 wires and
  surfaces them.
- **Deferring assembly until the genos surface is designed.** The PO could not use the client
  at all, which is why track 01 is the spine.
