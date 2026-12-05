# 09 — Roadmaps Ahead

> **Status: Draft v0.5 — authored by @tech-leader (co-author).** Supersedes v0.4.
> **Verified against the one roadmap, `docs/plans/ROADMAP.md`, 2026-12-05.**
> This chapter is the *game-design* view of the plan; the **authoritative delivery record is
> [`docs/plans/ROADMAP.md`](../docs/plans/ROADMAP.md)** — one roadmap, no versions. Nothing here
> opens a card or a workstream: it maps this GDD onto the phases the roadmap records and states the
> dependencies, so the PO can choose.

---

## 9.1 Where the project actually is

Read from the roadmap and the board — not from memory. The roadmap's §1 carries the compressed
record of every past version, and its §2 the live milestone:

- **V1–V6 delivered; V7 partly.** Population simulation (V1), spatial world and players (V2), the browser
  client (V3, decommissioned 2026-12-03 — the admin Playwright harness survives as
  `clients/admin-e2e`), relationships and reproduction (V4), playable society (V5, **released**),
  tick performance (V6), and economic closure with the operator plane and persistence durability
  (V7 — the balance spine is in band; its operator-plane and persistence tracks are not started).
- **V8 is the live milestone.** The Godot/C# desktop client reached "playable town" on 2026-12-05:
  see the town, read your own genos, read the town bell, choose an action with its cost and refusal,
  and open a building's dollhouse — each behind a gate that fails a merge. The floor is waiting on
  the PO's answer to *what is next*.
- **The open work is small and named.** Tickets `0001`–`0004` (no employers in a fresh town, a fresh
  client asking for thousands of chunks, an unbounded snapshot store, rectangular land-use edges),
  the deferred worldgen P6 resize/quarantine, and the un-started V7 tracks. Paths are in the
  roadmap's §3.

**Two standing constraints bound everything below.**

1. **Balance work is not a current priority**, while **performance work IS in scope** — the PO
   reversed that half of the ruling on 2026-11-28. V7's spine is economic closure, so balance work
   is opened only if the PO re-opens it; performance work is opened on its own cards.
2. **World sizing is atomic.** Building footprints, lot pitch and map extent move together or
   generation throws. This is a correctness gate, not a preference about batching work.

---

## 9.2 The phases this GDD implies

Five phases, each stated as: what it delivers, the technical gate that proves it, and where its
state is recorded. A phase is direction; its work becomes plan documents under `docs/plans/` and
tickets under `docs/tickets/`, never a numbered roadmap.

### Phase A — Client foundation (the bridge) — delivered

**Delivers:** the desktop client rendering the sim's world *from the contract*, owning the HUD and
sending intents, with no client-side generation and no hardcoded extent.

**Gate:** the client renders the world the server serves, at the server's extent, with no
client-side generation — and the required checks stay green.

**State:** delivered as V8's tracks 01–03 and gated (`--verify-assembly`, `--verify-hud`,
`--verify-genos-sheet`, `--verify-bell`). The browser client that this phase was originally written
against no longer exists; `docs/godot-ui-spec.md` is the reference now.

### Phase B — World and space (atomic) — delivered, with P6 deferred

**Delivers:** properly sized building footprints, the lot pitch that follows, and the map extent —
in one change — plus persistence of the world as a **spec** (seed + options + placements) with
tiles regenerated on demand. The product extent is 16 000×16 000.

**Gate:** the sim generates and persists a product-extent world without materialising per-read
work; fixtures, golden tests and visual baselines move in the same change.

**State:** delivered. Generation now runs **once at creation** into a dense tile plane (ticket
`0006`, decision `docs/decisions/2026-12-05-dense-tile-plane.md`); restore regenerates the plane.
The one open piece is worldgen **P6 — resize and quarantine**, deferred by the PO because growing is
append-only and shrinking needs an entity rule that buys nothing yet.

### Phase C — Interiors and personal space — first building delivered

**Delivers:** interiors — **player-only, private first**, roof cutaway on the same map; the scoped
`InteriorPlan` request and the replicated `InteriorLocation`. The desktop client renders
procedurally from tilesets.

**Gate:** a player enters a building, sees its rooms, and acts inside it, with the interior plan
never riding the world delta.

**State:** one building is delivered and gated (V8 track 05, `--verify-dollhouse` /
`--verify-dollhouse-affordance`). **D-V8-1** keeps `InteriorLocation` unbuilt: the genos is drawn at
the building's entry tile, because a per-room marker is replicated state, not a rendering detail.

### Phase D — Control and UX (the Sims layer) — server half delivered

**Delivers, server half:** the **action catalogue** read model, **structured cause payloads**, the
**day-ribbon** read models and the **digest grouping** projection. **Client half:** the intent dial,
the soma ring, the day ribbon, the town bell and the dollhouse.

**Gate:** every verb the dial shows is a contract verb, every number on the play surface carries a
server-stated cause, and the client contains no rule the server does not own.

**State:** both halves largely delivered — the catalogue, causes and digest exist server-side, and
the dial, soma ring, ribbon, bell and dollhouse are gated V8 surfaces. What remains is depth, not
foundation.

### Phase E — Social depth

**Delivers:** shared interiors (interiors V2), NPC interior access (explicitly **performance-gated**
by the PO's Q1 ruling — a separate feature, not a widening of Phase C), and player-to-player depth
beyond the V5 base.

**Becomes:** the next plan document after C, with its work tickets. **Depends on C** for anything
spatial. Not started.

---

## 9.3 The dependency graph, and the one ordering recommendation

```
A (client foundation ✅) ─→ B (sizing + extent ✅, P6 deferred) ─→ C (interiors, one building ✅) ─→ E (social)
                                                                        │
D-server (catalogue · causes · digest ✅) ─────────────────────→ D-client (dial · ribbon · bell ✅)
        ▲ no dependency on A or B
```

**The recommendation I would put to the PO: open Phase E's server half before widening interiors.**
Shared interiors need the same plan read and affordance contract the dollhouse already publishes, so
the server work is an extension of a delivered path, not a new one; the renderer can follow. The
converse still holds: **D's client surfaces need A**, and A is delivered, so the ordering risk that
made v0.4 cautious is gone.

---

## 9.4 Constraints on sequencing (kept from v0.4, extended)

1. **No balance or performance work** is scheduled by any phase above (standing PO ruling; balance
   deprioritised, performance in scope).
2. **World sizing is atomic** — footprints + lot pitch + extent together, or generation throws.
3. **The chunk constant and the snapshot message shape are decided once, in `Genelife.Contracts`,
   before a protocol change.** It is the only genuinely irreversible choice in the world protocol:
   pick it wrong and the protocol and both clients are redone.
4. **The one roadmap records delivered state; release checks are recorded there too.** V5's
   production release checks are complete; V8's checklist is a draft and is not sign-off. There is
   no separate release roadmap.
5. **No feature flags.** `DocsConsistencyTests` fails the build if `FeatureFlags` reappears, so a
   dual-path transition must be expressed as config + protocol versioning.
6. **Every phase carries its own verification tier**, and the required checks stay green — a phase
   that needs a red to make progress is not ready to be a phase.
7. **Docs that carry a number move with the number.** The world extent has a named doc surface (the
   roadmap, the archived migration dossier, the client's own `city-map` note); a half-migrated doc
   set is how the next reader gets a wrong answer.

---

## 9.5 What this chapter does not decide

- **Which phase starts, and when.** That is the PO's call; this chapter maps the GDD onto the
  phases and names the dependencies.
- **How a phase is named.** There is no V-number to assign any more: a phase becomes a plan
  document under `docs/plans/` and its work tickets, and `docs/plans/ROADMAP.md` records direction
  only. The roadmap is not a queue and a ticket never cites it.
- **Chunk size, world extent and the shape of the interior payload** are recorded here as decided
  inputs, not re-opened. Changing one of them re-does the phases that consume it.
