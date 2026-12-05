# The roadmap — V1

> **One roadmap, no versions.** This document is direction, not work: the work lives in
> `docs/tickets/` (what to do next) and the plan documents under `docs/plans/` (how one piece is
> shaped). Nothing here opens a card, and a ticket never cites this file.
>
> It replaces the versioned roadmaps (`roadmap-v1` … `roadmap-v8`) and the release roadmaps
> (`release-roadmap-V5`, `release-roadmap-V8`) that used to sit beside it. Their delivered detail
> was compressed into "Where the game is" below; their full text lives in git history at
> `5984fb3` and earlier. **Do not put it back.**

---

## 1. Where the game is

| Version | What shipped | Evidence it shipped |
|---|---|---|
| **V1 — Realistic population simulation** | Backend + admin only. Economy (company accounts, ledger, payroll, arrears, revenue, tax, pensions, credit, insolvency), housing (households, rent, utilities, eviction, construction), life stages (aging, schools/skills, work, retirement, health/mortality, estates, immigration). Integer-cent `Money`, 1,200 ticks/year, derived indices, collect → decide → apply, `SimulationRandom` streams. | 329 passed / 2 skipped at the time; 1k/2k/5k performance guardrails; restore coverage incl. legacy snapshots and a 10-year scenario. |
| **V2 — Spatial world, buildings and player presence** | Deterministic tile map, building footprints and placement, player spawn/intent drain, movement and pathfinding, map read API and admin map console, AOI/viewport, map projections. `TilePosition` authoritative, `Location` derived; map raised from 256² to the product extent by the world-scale migration. | 341 passed / 2 skipped. Occupied-building relocation (`RelocateBuildingCommand`) and `CommuteMode.Animate` (default-on, with a 2,000-genos budget test) both landed. |
| **V3 — Browser game client** | A browser-only 2D client (TypeScript + Vite + PixiJS + SignalR) over the V2 server: RLE map, camera, presence/interpolation, viewport, input, HUD, reconnect. No client authority. **Decommissioned 2026-12-03** — the browser game client is gone; its admin Playwright harness survives as `clients/admin-e2e`. | 358 server / 0 failed and 148 client tests at the time; fixture and live Playwright suites passed. |
| **V4 — Relationships, attraction and reproduction** | Traits and inheritance, relationship edges, explainable attraction, pairing and household merge, pregnancy/birth/newborn factory, childhood gates, widowhood/guardianship, relationship-ordered inheritance with minor trusts, family read model and admin page. Schema 5 → 11. | 531 / 0 failed / 2 skipped on PostgreSQL; decade replay, seed sweep, 2,000-genos ten-year run (p95 ~3.1 ms), 30-year continuity. `CohabitOnPairing` stayed opt-in. |
| **V5 — Playable society** | Player life (jobs, housing, consumption, family actions, aging/death/heir continuation), appearance derived from traits/age/sex, utility networks and grocery/nutrition, social (presence, chat, friendships, player partnerships, venues, moderation), live operations and scale. Schema 11 → 15. **Released.** | 560 domain + 69 API integration + 33 performance/release tests; 178 browser tests; 2k decade p95 35.6 ms, 32-player p95 0.88 ms. Production release checks complete (30-minute soak, 32-player soak, 2,000-genos decade, schema 11 → 15 migration + rollback, appearance and consumption acceptance, release evidence record). |
| **V6 — Tick performance** | Runtime/GC tuning, hot-path allocation trims, `ReaderWriterLockSlim` replacing the global lock, cadence phase staggering (`StaggerCadence`, **on by default**), sampled per-system timing, pathfinding iteration cap, dedicated simulation thread, async snapshot build. Parallel per-entity passes were measured and **removed** — the passes are serial-only. | 1k p95 2.74 → 0.20 ms, 5k p95 6.43 → 5.95 ms, allocation roughly flat; 32-player soak passes; 5k month-boundary tick 56–62 ms → 2–20 ms with production overruns 3 → 0. |
| **V7 — Economic closure, operator plane, persistence durability** | Rent burden, wealth Gini and wage share of firm revenue back inside their bands (`ede655b` rebalance plus the consumer-budget indexation); company-failure band has a target and an assertion; metric naming rule (harness + aggregation) enforced by a test. | `BalanceScenarioTests` green at 60/200/1k/2k; band table in §3. Tracks 2 (operator plane) and 3 (persistence durability) are **not started**. |
| **V8 — Desktop client (Godot 4.7 / C#)** | The live milestone: one runnable client over the replicated world — map, HUD, camera, genoses, the genos sheet, the town bell, the intent dial and one building's dollhouse. Reverses V2/V3/V5's "no native client" direction deliberately. | Five gates green (§2). Release sign-off is **not** given: the V8 release checklist was a draft flat list, and it is recorded here rather than kept as a separate roadmap. |

**The shape in one line:** the simulation and the society are mature; the desktop client now exists
and is gated; the open work is world generation and a small set of correctness defects (§3).

---

## 2. The live milestone — V8 "playable town"

The definition, in one sentence: **a player can open the app, see the town, read their own genos,
act on the world, and open a building — and every one of those five things fails a merge if it
breaks.** Milestone reached 2026-12-05; the floor is waiting on the product owner's answer to *what
is next*, and nothing beyond it is dispatched.

| # | The player can… | Gate (count pinned in `GeneLife.Desktop/scripts/ci/gate-floors.txt`) |
|---|---|---|
| 1 | see the town and move through it | `--verify-hud` (81/81) + `--verify-assembly` (7, nine negative controls) + `--verify-macro` (14) + `--verify-genos-select` (22) |
| 2 | read their own genos: sheet, household, cause lines | `--verify-genos-sheet` (49, floor moved 43 → 49) + `--verify-soma` (41) |
| 3 | read the town bell | `--verify-bell` (75, control 10) |
| 4 | choose an action from the intent dial and see its cost and its refusal | `--verify-dial` (47, 38-code / 10-reason pin) |
| 5 | open a building's dollhouse and see rooms, objects and who lives there | `--verify-dollhouse` (74) + `--verify-dollhouse-affordance` (41) |

Every gate is headless. **What green does not claim:** no live-server test has opened a dollhouse
end to end (the gates are fixture-driven); the causes route is proven to be *asked* by a
path-recording transport, not exercised against a running server; and an unselected player is
refused (`not_owner` / `genos_not_found`), not silently opened as a sentinel genos.

### Decisions the milestone records (made 2026-12-04)

- **D-V8-1 — no per-room marker in V1.** The dollhouse draws the genos at the building's published
  entry tile; `InteriorLocation` stays unbuilt. It is replicated state that must join
  `GenosesEqual`, so it is not a rendering detail.
- **D-V8-2 — a player may read their own genos' household and causes, including the household
  members' names and cause lines.** *Reversed on 2026-12-05:* a player may now read **any** genos's
  published detail, whoever controls it — the household
  (`GET /api/family/genoses/{id}/household`), the causes (`GET /api/causes/{id}`), and the one
  genos's traits and relationships (`GET /api/family/genoses/{id}`) — with each route stating
  `Player` on itself (GLF-53) and a missing genos answering 404, never 403. `GET /api/causes/me` is
  still the caller's own genos; the paged list and `/api/family/traits` stay admin-only, and no
  admin policy is loosened. Decision:
  `docs/decisions/2026-12-05-a-player-reads-any-genos.md`.
- **D-V8-3 — the worldgen manifest is versioned, not refused.** Old saves keep loading against the
  manifest they were written with; new chunks use the new pass. That is why worldgen's first real
  halo consumer can land without a save-breaking event, and it is **not** part of this milestone
  (P6 resize + quarantine stays deferred).
- **The `GLF-17` disagreement, recorded rather than picked.** `D-V8-3` describes a versioned
  manifest, but `Genelife.Application/Persistence/PersistedMapCodec.cs:176-181` **throws**
  `InvalidOperationException` on any pass-manifest mismatch ("this world must be regenerated — it
  cannot be restored"), so as the code stands a manifest change **is** a save-breaking event and
  D-V8-3 is not yet true of the system. `GLF-17` resolves it as a code card, and it may go either
  way: version the manifest, or keep the refusal and re-rule the decision. Until it lands neither
  sentence may be quoted alone — and the halo finding does not depend on the answer, because no
  generation pass can consume a halo either way.

The milestone's exit criteria were: all five rows pass in CI with a negative control and a pinned
count; tracks 01–03 delivered, track 04 all five interaction models delivered, track 05 at one
working building; `--verify-hud` still 81/81 and `--verify-assembly` still green; and no
critical-path card in `doing`. The original milestone file and the per-track client status page are
in git history at `5984fb3` and earlier — this section is their compressed, current record.

---

## 3. Where it is going

### Open tickets

| Ticket | What it is |
|---|---|
| [`0001`](../tickets/0001-a-fresh-town-has-no-jobs.md) | A fresh product-extent town has **no employers**: the 64-tile headquarters search finds no lot with road frontage, so every company is skipped and every worker is a job seeker with nowhere to apply. |
| [`0002`](../tickets/0002-fresh-client-asks-for-thousands-of-chunks.md) | A genuinely fresh client asks for thousands of chunks in one batch and stalls the simulation it just joined (10 s fetch ceilings, 1,046 dropped ticks observed). |
| [`0003`](../tickets/0003-snapshot-store-grows-without-bound.md) | The SQLite snapshot store grows without bound (9.53 GB observed for one world) and `ORDER BY tick DESC LIMIT 1` lets a stale, unloadable snapshot outrank the live world. |
| [`0004`](../tickets/0004-land-use-zone-edges-still-rectangular.md) | Land-use zone edges still render as rectangles: the zone warp (±3–7 tiles) is smaller than the client's 16-tile ground raster pitch, so every deviation lands inside one cell. |

Ticket `0005` is retired (its shape was rejected) and `0006` is done; both numbers stay retired.

### World generation

- **Generation runs once at creation** (ticket [`0006`](../tickets/0006-bulk-map-generation-at-creation.md),
  PR #339). The pass pipeline executes once, in concurrent 256-row bands, into a dense
  `TileFlags[width * height]` plane; a read is an array index. The lazy per-chunk renderer is gone
  for generated worlds, and restore regenerates the plane through the same bulk path. The cost moved
  to creation and boot: the owner measures **~3.5 minutes** for a new product world by hand (the
  repository records only "minutes of CPU, not seconds"; no gate measures it), where a cold viewport
  used to pay it under the world write lock. The dated decision is
  `docs/decisions/2026-12-05-dense-tile-plane.md`.
- **`worldgen-rewrite` P6 (resize and quarantine) is deferred** by the PO: growing the map is
  append-only and nearly free with chunk-local addressing; shrinking must quarantine out-of-bounds
  deltas and needs an entity rule that buys nothing yet. Plan: `docs/plans/worldgen-rewrite/README.md` §4 P6.
- **P1–P5 are delivered.** The store, journal, compaction, per-chunk revisions, diff channel,
  mutation command layer, persistence v1 and the neighbourhood halo all exist. P5's measured
  conclusion is that **no generation pass can consume a halo** (`GLF-47`): every pass declares
  `ReadRadius => 0` and is a per-tile function of a world-scale model, so the first real consumer is
  mutation-time re-bake after an edge edit, not a generation change. A radius change is a manifest
  change either way, so it stays a separate card — and what that change costs is the `GLF-17`
  disagreement above.

### Balance bands (V7's spine)

The bands are asserted, not aspirational. The rule they follow: **a metric names its harness and
its aggregation** — the test that produced it and the filter/instant applied — because two rows
labelled the same way can be different quantities.

| Band | Population / seed | Target | Value at V7 start | Source |
|---|---|---|---|---|
| Rent burden | 60 / 200 / 1k / 2k, seed 21 | <= 0.40 | 0.2093 / 0.2917 / 0.3359 / 0.3446 | `BalanceScenarioTests.AssertBalanceBands` |
| Wealth Gini | 60 / 200 / 1k / 2k, seed 21 | <= 0.70 | 0.50 / 0.55 / 0.57 / 0.57 | `BalanceScenarioTests.AssertBalanceBands` |
| Unemployment rate | 200, final year | <= 0.10 | asserted green | `BalanceScenarioTests.AssertTargetBands` |
| Homeless households | 200, final year | 0 | asserted green | `BalanceScenarioTests.AssertTargetBands` |
| Pension funding ratio | 200, final year | 0.80 – 2.00 | asserted green | `BalanceScenarioTests.AssertTargetBands` |
| Wage share of firm revenue | 60 / 200 / 1k / 2k, seed 21, final year | <= 1.00 | 0.895 / 0.811 / 0.794 / 0.798 | `BalanceScenarioTests.AssertBalanceBands` |
| Housing vacancy rate | 200, final year | <= 0.12 | asserted green | `BalanceScenarioTests.AssertTargetBands` |
| Money supply growth | every scale | <= 0.10 | asserted green | `BalanceScenarioTests.Ten_year_balance_report` |
| Conservation gap / sink delta | every scale | 0 | asserted green | `BalanceScenarioTests.Ten_year_balance_report` |
| Company failure rate | 60 / 200 / 1k / 2k, seed 21 | <= 0.15 /yr (warn 0.15, fail 0.30); the external 0.02 /yr floor is retired as a non-target | decade peak 0.1667 / 0.0714 / 0.0313 / 0.0080; decade mean 0.017 / 0.007 / 0.005 / 0.002 | `BalanceScenarioTests.AssertCompanyFailureBand` |
| Health warnings | 2k, 10 years | no target | 18 (family harness, `Warn`-only, final instant) vs 3 (balance harness, `Warn` + `Fail`, final year) | `FamilyReleaseScenarioTests` / `BalanceScenarioTests` |
| Reproduction warnings | 200, 30 years | no target | 9 `Warn` issues (non-blocking) | `FamilyReleaseScenarioTests.ThirtyYearContinuity` |
| Vacancy / overcrowding under `CohabitOnPairing` | 200, 30 years | <= ~20% / 0 | 20.3% → 32.3% vacancy, overcrowded 9 → 9 | `CohabitationComparisonTests.ThirtyYearCohabitationComparison` |

Still open in the spine: health and reproduction warnings have no target; a band failure names its
value but not its report file, so reconciling one costs a bisect; no test may carry an "expected
red"; `CohabitOnPairing` is still opt-in (default `false`); and the `StaggerCadence` switch still
exists even though staggering is on by default (retiring the switch is V7's track-1 item). **Balance
work is deprioritised by the PO; performance work is not** — the earlier performance freeze was
reversed on 2026-11-28, so do not cite it.

### Operator plane and persistence durability (V7 tracks 2 and 3, not started)

- Legacy admin mutations still wait up to 50 ms for the next tick; the target shape is
  `202 Accepted` + `/api/commands/{id}`.
- The migration/rollback rehearsal is still a manual step, not automation.
- Read-model staleness guards are not built. What exists today is
  `Genelife.Domain.Tests/Snapshots/ReadModelStalenessTests.cs`: per producer, it names every
  read-model field that producer does not write, and its `ProducerCoverage` table carries the reason
  for each gap. The only true orphan is `GenosDocument.SkillTotal` (no producer writes it);
  `ChatMessageDocument`, `SocialReportDocument` and `ModerationActionDocument` are written ad hoc by
  stores rather than by a projection, so no producer guard covers them and the test names them as
  deliberately uncovered.

---

## 4. Standing rules worth keeping in one place

- **Working before performant.** A feature lands working and is optimised afterwards; a phase that
  needs a red to make progress is not ready to be a phase.
- **A ticket never cites a roadmap.** A ticket points at the evidence under `docs/research/` and the
  plan under `docs/plans/` that justify it — never at this file. Roadmaps are direction, not work.
- **A roadmap is direction, not work.** It states where the project is going; it does not open a
  card, assign anything or schedule a phase.
- **Server authority everywhere.** The client never mutates the world; player actions are typed
  intents drained at tick start under the write lock, and admin mutations are typed commands.
- **Determinism.** `Random.Shared` is banned; randomness comes from named `SimulationRandom`
  streams; iteration order is stable; replay tests run at every stage.
- **Money conservation.** Integer-cent `Money`, every transfer ledgered, balance bands reported at
  1k/2k, and the conservation gap asserted to be zero.
- **Collect → decide → apply.** No entity mutation inside query callbacks; derived indices are
  rebuilt on restore.
- **Docs that carry a number move with the number.** A half-migrated doc set is how the next reader
  gets a wrong answer.
- **Every metric names its harness and its aggregation** (see §3), so a quoted number can be re-run
  instead of believed.

---

## 5. History note

The versioned roadmaps (`docs/plans/roadmap-v1` … `roadmap-v8`), the release roadmaps
(`docs/plans/release-roadmap-V5`, `release-roadmap-V8`) and their index (`docs/plans/ROADMAPS.md`)
were **deleted in this change**. They are not lost: they live in git history at `5984fb3` and
earlier, which is where a reader who wants the original per-step detail should look. Their
delivered facts were compressed into §1–§3 above, and the release checklists they carried are
recorded here as state (V5 complete; V8 draft and unsigned), not as separate documents. The Hermes
kanban board was retired on 2026-12-04 and its doc was deleted with it, its text living in git
history at `776efce` and earlier.

**Do not restore their content here.** One roadmap, no versions.
