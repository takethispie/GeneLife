# Milestone — V8 "playable town"

**Recorded:** 2026-12-04 · **Owner:** the product owner · **Scribe:** god (Michael) · **Status:** OPEN

This is the first milestone the floor has had. Everything before it was cards. The previous "0.1"
GitHub milestone is closed/empty and carries no meaning; roadmap-v8's track list (01–05) says what is
built, not what "done" means. This file says what done means, and what happens when we get there.

## The definition, in one sentence

**A player can open the app, see the town, read their own genos, act on the world, and open a
building — and every one of those five things fails a merge if it breaks.**

## The five things, each with the gate that proves it

| # | The player can… | Gate | State at recording |
|---|---|---|---|
| 1 | see the town and move through it | `--verify-hud` (81/81, count pinned) + `--verify-assembly` + `--verify-macro` + `--verify-genos-select` | **green** — track 01 DELIVERED |
| 2 | read their own genos: sheet, household, cause lines | `--verify-genos-sheet` (planted prose read fails it) | gate green; **data blocked** — household/cause reads are `Admin`-only (`FamilyEndpoints.cs:38-39`, `CauseEndpoints.cs:20-21`) → GLF-14 |
| 3 | read the town bell | `--verify-bell` (75 checks, control 10) | **green** — landed as client #104 |
| 4 | choose an action from the intent dial and see its cost and its refusal | `--verify-dial` (to build) + AC-4a catalogue parity + AC-4b faithful render | **not built** — no `Dial`/`Intent` symbol in the client; catalogue kinds 18–21 landed server-side |
| 5 | open a building's dollhouse and see rooms, objects and who lives there | `--verify-dollhouse` + `--verify-dollhouse-affordance` (to build) | spec closed (track 05); read model **not built** → GLF-7 |

Soma ring (`--verify-soma`) is part of 2: it renders the same genos facts. It is writable now because
the four quarters are the published needs, and its polarity is pinned (low = urgent) in
`docs/track04-design-acceptance.md` §2b.

## Exit criteria

1. All five rows above pass their gate **in CI**, each with a negative control that fails it and a
   pinned count (the count is part of the gate, not a comment).
2. Tracks 01–03 DELIVERED, track 04 all five interaction models DELIVERED, track 05 at one working
   building — as recorded in `docs/plans/roadmap-v8/STATUS.md`, which must cite files and gates, never
   assert.
3. `--verify-hud` still 81/81 and `--verify-assembly` still green: this milestone adds gates, it never
   relaxes one.
4. No open card on the critical path (GLF-7, GLF-14, GLF-18, GLF-20, GLF-31, GLF-12) is in `doing`.

## What happens when it is reached

**Ask the product owner what is next. Do not propose, draft or start the next milestone.**
The floor stops at the boundary, reports the five gates with their evidence, and waits. This is a
standing instruction from 2026-12-04 and it outranks any queue the agents have left.

## Decisions this milestone records (made 2026-12-04)

- **D-V8-1 — no per-room marker in V1.** The dollhouse draws the genos at the building's published
  entry tile; `InteriorLocation` stays unbuilt. It is replicated state that must join `GenosesEqual`
  (GDD ch.08 §8.5(3)), so it is not a rendering detail.
- **D-V8-2 — a player may read their own genos' household and causes, including the household
  members' names and cause lines; a player may not read another household's.** Implemented as a
  player-policy path, never by loosening the admin endpoints, and with a test that another household
  still 403s.
- **D-V8-3 — the worldgen manifest is versioned, not refused.** Old saves keep loading against the
  manifest they were written with; new chunks use the new pass. Therefore worldgen's first real halo
  consumer can land without a save-breaking event, and it is **not** part of this milestone
  (P6 resize + quarantine stays deferred per the earlier PO decision).
  **They disagree, and this file says so rather than picking one (recorded 2026-12-05).** The ruling above
  describes a versioned manifest; `Genelife.Application/Persistence/PersistedMapCodec.cs:176-181`
  **throws** `InvalidOperationException` on any pass-manifest mismatch — *"this world must be regenerated
  (POST /api/map/create) — it cannot be restored"* — so as the code stands today a manifest change **is** a
  save-breaking event, and this decision is not yet true of the system. The resolution is a code card
  (`GLF-17`), which may go either way: version the manifest, or keep the refusal and re-rule the decision.
  Until it lands, neither sentence may be quoted alone — and the halo finding does not depend on the answer:
  no generation pass can consume a halo either way, so the first real consumer is mutation-time re-bake, not
  a worldgen change.

## Explicitly out of scope

Relationships, social needs, or a resident ever refusing a conversation (talk is a verb with no
counter-offer, GLF-29); a second floor or a floor selector; cooking; room warmth/light/clutter;
multiplayer interiors; a per-room marker (D-V8-1).

## How to check this file is still true

The gates print their own counts; do not trust this table. Run the five gates in `GeneLife.Desktop`:

```
--verify-hud  --verify-assembly  --verify-macro  --verify-genos-sheet  --verify-bell
--verify-genos-select  --verify-soma  --verify-dial  --verify-dollhouse
```

and compare against `GeneLife.Desktop/.github/workflows/desktop-ci.yml`, which is the only thing that
decides whether a merge is allowed.
