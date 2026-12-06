# Pathing at 32000×32000 — hierarchical chunk pathing vs the local-movement rule

> **SUPERSEDED 2026-11-30 — the extent ruling this dossier rests on has been replaced.** The
> "Ruling in force" below (PO, 2026-11-28: the world extent is 32000×32000) was superseded when the PO
> halved the product world extent to **16000×16000** (sim #188 / client #53); the authority for the
> extent is now **`MapOptions.Default`** (`Genelife.Domain/Map/MapOptions.cs`). This dossier is kept
> verbatim as the record of the phase-6 pathing decision — read every "32000" below as the extent in
> force when it was written, not as today's — and its section references still resolve against
> `docs/archive/world-scale-migration-32000.md`.

> **MIGRATION PHASE 6 (the last phase).** This is the decision the phase table calls *"Hierarchical/chunk pathing
> **or** the local-movement rule"* (`docs/archive/world-scale-migration-32000.md:285`), raised as open item **D-A**
> at `:341-343`. It answers §3.3's last row (`:148`): what happens to `TilePathfinder`'s 4096-tile budget when the
> world is 32000 tiles wide.

**Author:** @roberto (Solution Researcher) · **Date:** 2026-11-29 · **Branch:** `docs/roberto/world-pathing-phase6`
**Verified against:** `develop` @ `82b4e6b` · **Card:** *"research(pathing): decide hierarchical chunk pathing vs the local-movement rule (world phase 6)"* (`t_5717b2fc`)
**Ruling in force:** PO, 2026-11-28 — the world extent is **32000×32000** and is not re-opened (`MapOptions.cs:44-45`).
**Ground truth taken as given:** phases 1–4 landed (#111, #119, #126, #127), phase 5's Godot half live-proven, extent
ruled. This card produces **the decision and its evidence**, not the change.

**Scope line.** Docs-only. No `.cs` file, no client file, no map is changed by this PR. Every claim about *this*
codebase carries a `file:line` read against `82b4e6b`. Every measured number is marked **measured** and is
reproduced by the probe in Appendix A. Nothing here is balance or performance work: this is a **movement-model
correctness decision**, and the fix shape below is deliberately mechanism, not tuning.

---

## 0. The question, and the answer in one paragraph

At 32000×32000, does the simulation need **hierarchical (chunk-level) pathing**, or does it adopt a **local-movement
rule that never needs a long path**? **Recommended: the local-movement rule.** The reason is not that hierarchical
pathing is hard — it is that a cross-city path at this extent is not a *pathfinding* problem at all. The live world's
**first home and first workplace are 13,320 tiles apart** (measured, §1.2), which is **3.25×** the pathfinder's hard
cap and **74 minutes** of walking at the shipped commute speed against a **3.75-second** work shift. No pathfinder
makes that a sane commute; hierarchy would let the sim *compute* a route that is still meaningless to walk. The
added work of the local rule is one predicate plus honest failure reporting; the world's only real movement is
already local — today it just *fails silently* instead of being *defined*. Hierarchy stays on the table for exactly
one entity (the player) as a bounded, reversible follow-up, and §9 asks the owner to settle that boundary.

---

## 1. What the sim actually does today — measured, not derived

### 1.1 The movement surface, `path:line`

| Artefact | What it does | Line |
|---|---|---|
| `TilePathfinder.FindPath` | A* over `WorldMap`, 4-neighbour, Manhattan heuristic; `maxLength` caps **both** path length and nodes expanded | `Genelife.Domain/Map/TilePathfinder.cs:13-18,36-41,57,64,87` |
| `MovementOptions` | `PathRequestBudgetPerTick = 32`, `MaxPathIterationsPerTick = 16_384`, `MaxPathLength = 4096`, player `4f` tiles/s | `Genelife.Domain/Map/MovementOptions.cs:6-13` |
| `PathfindingSystem` | takes ≤32 pending requests/tick, per-request limit `min(budget*256 = 8192, remaining)` | `Genelife.Application/Systems/PathfindingSystem.cs:34,36,44` |
| on failure | clears the route and sets `MoveTarget.HasTarget = false` — **no error, no feedback** | `PathfindingSystem.cs:47-56`; `MovementSystem.cs:66-71` |
| `MovementIndex` | one `Queue<TileCoord>` route per entity | `Genelife.Domain/Map/MovementIndex.cs:16,23-27,42-46` |
| NPC commute | `MoveTo` → `RequestPath`, **`CommuteOptions.Mode` default = `Animate`** | `Genelife.Application/Systems/WorkScheduleSystem.cs:194-223`; `CommuteOptions.cs:12-13` |
| NPC commute, abstract branch | `Abstract` sets `TilePosition` directly (teleport) — *this already exists* | `WorkScheduleSystem.cs:199-208` |
| player move | `MoveIntent` → the **same** `RequestPath`/`TilePathfinder` | `SimulationEngine.cs:1313-1314,1415`; `Contracts/Intents/Intent.cs:16` |
| travel-time read | `TravelTicks` runs `FindPath(..., 4096)` and returns **0** when it is null | `PlayerActionService.Actions.cs:1306,1313` |
| tick clock | `TicksPerSecond = 20`; `MovementSystem` advances by `deltaTime(seconds) * SpeedTilesPerSecond` | `SimulationLoop.cs:14`; `MovementSystem.cs:76` |
| shared chunk constant | `MapChunkProtocol.ChunkSize = 64`, owned by `Genelife.Contracts`; 500 chunks/side at 32000 | `Genelife.Contracts/Dtos/MapChunkProtocol.cs:37,76-77` |

Two facts fall out of the table before any measurement:

1. **There is exactly one pathfinder, and everybody uses it** — NPCs (`WorkScheduleSystem.cs:222`) and the player
   (`SimulationEngine.cs:1415`) alike, over the same whole-world `WorldMap`.
2. **A path that does not fit returns `null`, and `null` is silent** — the route is cleared and the target dropped
   (`PathfindingSystem.cs:47-56`). There is no notion of "too far", only "no route".

### 1.2 The measurement

Placement is not random: zone is a **property of the lot id** (`MapGenerator.cs:283-303`), lots are enumerated
column-major from the world's min corner (`MapGenerator.cs:241-275`), and both housing and offices take the
**lowest-id lot in their zone** (`WorldMap.cs:70-95,409-436`; `ZoneFor` at `:569-575`). The zone id bands are
therefore **geographic bands**. Running the live placement code (`WorldMap.TryChooseAnchor`) on the default world
(probe, Appendix A) gives:

| Fact | Value |
|---|---|
| Extent / effective road pitch / lots | 32000×32000 · `RoadSpacing = 24` · **1,774,224 lots** (generate+load **83–97 ms**) |
| Residential band | lots `0..739,259`, **x-span 13,296 tiles** (first anchor `(-15983,-15983)`) |
| Commercial band | lots `739,260..1,108,889` (first anchor `(-2663,-15983)`) |
| Education band | lots `1,108,890..1,256,741` (first anchor `(3985,1)`) |
| **live home #1 → office #1** | **Manhattan 13,320 tiles** — `TryChooseAnchor` returns `(-15983,-15983)` and `(-2663,-15983)` |
| home → school | Manhattan **35,952 tiles** |
| `FindPath(home, office, maxLength=8192)` | **`NULL` after 8,193 expansions, 22 ms** |
| `FindPath(home, next lot, maxLength=4096)` | **24 tiles, 25 expansions, 0 ms** |
| 13,320 tiles at the shipped 3 tiles/s | **74.0 minutes** walking, one way · shift = **3.75 s** |

### 1.3 Reading the measurement

- **The status quo is worse than either candidate.** At the shipped defaults the *live* commute route cannot be
  solved at all: `FindPath` exhausts its entire 8,192-expansion budget and returns `null`. The "4096 budget already
  caps work; correctness bounded" line in the phase table is **true about the cost and misleading about the
  behaviour** — the cap does bound the work, and the work it bounds is *guaranteed to produce nothing*.
- **Local movement already works, and cheaply.** Home → next lot is 25 expansions. The existing pathfinder is
  perfectly adequate for the distances that are actually meaningful.
- **The problem is geometry, not the algorithm.** Zoned bands put homes and workplaces 13,320 tiles apart *by
  construction*, in the default world, for the first building of each kind. A different pathfinder moves neither
  number.
- **Every far-clicking player gets a silent no-op.** `ApplyMoveIntent` (`SimulationEngine.cs:1415`) accepts the
  target, `RequestPath` queues it, `FindPath` fails, the route is cleared (`PathfindingSystem.cs:47-56`). The
  player sees a stuck character and no error code.

---

## 2. Where the design documents disagree with the code

Per the house rule, a design document disagreeing with the code is a finding, not something to smooth over. Each of
these is quoted with its own line, and the code line that contradicts it.

| Document says | Code says | Verdict |
|---|---|---|
| `docs/plans/ROADMAPS.md:37` — *"256×256 default"* | `MapOptions.cs:44-45` — `Width = Height = 32000` | **stale** (already tracked in the migration doc §3.7) |
| `docs/GDD/03-world-and-space.md:12` — *"Default map: 256×256 tiles."* | `MapOptions.cs:44-45` | **stale** |
| `docs/GDD/03-world-and-space.md:20` — *"the default `RoadSpacing = 12` gives an 11×11 lot"* | `MapGenerationOptions.cs:11` — `RoadSpacing = BuildingFootprints.MaxDimension + 1` = **24** → a **23×23** lot (`BuildingFootprints.cs:35`) | **stale**; the footprint change (PR #105 lineage) moved the pitch and the GDD didn't move with it |
| `world-scale-migration-32000.md:130` — `MapGenerationOptions.cs:7 \| RoadSpacing = 12` | `MapGenerationOptions.cs:11` = 24 | **stale line + stale value** |
| `world-scale-migration-32000.md:82` — *"lots ≈ (32000/12)² ≈ 7.1e6"* | measured **1,774,224** lots at pitch 24 | **stale** (the estimate is 4× high) |
| `world-scale-migration-32000.md:124,127` — `MapGenerator.cs:21-44` allocates a dense `TileFlags[area]`; `:199-227` hashes every tile | `MapGenerator.cs:40` uses `TileGrid.Lazy` (`TileGrid.cs:39`); signature = spec hash at `MapGenerator.cs:340-360` | **stale** — phase 1 landed the fix these lines described as pending |
| `docs/GDD/03-world-and-space.md:72-73` — *"genoses commute"* | `WorkScheduleSystem.cs:14-18` — *"Commuting is abstract; shifts only change presence"*; and `CommuteOptions.cs:12` defaults to `Animate` | **contradiction** — the code comment promises abstraction, the default config requests animation, and the animation cannot solve at 32000 |

**No document in the tree states a movement rule for a 32000 world.** Migrating `docs/research/` and `docs/GDD/` by
content search yields the *question* (§3.3 row, D-A) and the *presence* semantics, and nothing that declares whether
an NPC may walk across the city, or whether movement is bounded to a locality. That unstated decision is exactly why
this card exists — and it is the gap the recommendation closes.

Also worth noting for the implementing card: **the first claimant builds a world at `MapOptions.Default`, the
engine's placeholder is `MapOptions.Scaffold` (256)**, and both are config (`MapOptions.cs:29,39`) — so a movement
rule keyed on a *literal* world size would be wrong for the same reason `SpatialIndex.CreateDefault`'s old
`halfExtent: 1000f` was wrong. The locality bound must be a **distance**, not a size.

---

## 3. The two options, defined against the code

### 3.1 Option A — hierarchical / chunk-level pathing

Keep the "any two tiles can be connected by a walk" model and make the pathfinder finite at 32000.

**Implementation surface** (no line-level design: that is the implementing card's job):

1. A **chunk graph**: for each 64-tile chunk (`MapChunkProtocol.ChunkSize`, `:37`; ≤500×500 = 250,000 chunks at
   32000) derive whether it has a traversable corridor, **from the pure classifier**, never a stored grid — this is
   Rule 1 of the migration doc §4.1 and it is already how `ChunkTerrain.Dominant` reads a chunk.
2. A **chunk-level A\*** over that graph to produce a corridor of chunks.
3. A **corridor-local tile A\*** — reusing `TilePathfinder.FindPath` with the corridor as its bounds — stitched at
   the corridor ends.
4. A **route memory model**: crossing the city is 13,320 tiles, and `MovementIndex` stores **one `TileCoord` per
   path tile** (`MovementIndex.cs:16`). ~13k × 8 B ≈ **107 KB per commuting NPC**, held in the per-entity
   `Queue<TileCoord>` (`MovementIndex.cs:16`) that `MovementSystem` dequeues one tile per step.
5. Optionally the player's rougher long routes must be reported to the client (the client has no pathfinder today —
   `grep` finds none in `GeneLife.Desktop/scripts`), so the route is a server artifact either way.

**Effort: M–L.** The cost is dominated by the chunk graph's correctness under water (a 2% water fraction can sever a
chunk; `MapGenerator.cs:118-151`) and by (4), the route-size model, which is a *new* memory contract.

### 3.2 Option B — the local-movement rule

Define movement as **local**: a walk is never longer than a bounded radius, and any longer relocation is
**abstracted**, not walked.

**Implementation surface:**

1. A **locality radius** owned by `Genelife.Contracts` next to `MapChunkProtocol.ChunkSize` (`:37`) — the same
   "one shared constant, never a client literal" discipline §4.4 already mandates for chunks. The natural value is a
   small multiple of the chunk (64 → 128 tiles); §7 gives the arithmetic for the band.
2. A **locality predicate** in `MovementIndex.RequestPath` / `PathfindingSystem.Update`: a request beyond the radius
   is not queued as a walk. The `maxLength`/`MaxPathIterationsPerTick` caps **stay** as a defence (a buggy request
   must still be bounded) — they become a backstop, not the model.
3. **Abstraction for cross-locality relocation.** This already exists: the `CommuteMode.Abstract` branch sets
   `TilePosition` directly (`WorkScheduleSystem.cs:199-208`). The rule is to make that branch the *policy*, not the
   exception, for anything beyond the radius.
4. **Honest failure.** A player target beyond the radius must return an **explicit** resolution — a
   `too_far` rejection or an abstraction — instead of the silent `HasTarget = false`
   (`PathfindingSystem.cs:47-56`, `MovementSystem.cs:66-71`). This is the one user-visible bug the status quo ships.
5. **Tests**: a request inside the radius still paths (the 24-tile case already proves the mechanism); a request
   beyond it is rejected-or-abstracted and never enters the path queue; a player far-click returns a code.

**Effort: S for 1–4; the placement policy (5, below) is the expensive half and is a separate decision.**
The rule itself does not require homes and workplaces to be close: with it, an NPC walks **within its locality**
(wander, errands, visits) and the home↔work transition is the abstract branch — which is *already* what
`WorkScheduleSystem.cs:14-18` declares commuting to be. Making the *visible* commute real requires a placement
affinity (home near work), and that is a **placement** change (neighbourhood/district model), not a pathing change.

### 3.3 Comparison

| | A — hierarchical/chunk pathing | B — local-movement rule |
|---|---|---|
| Fit with the design doc | Contradicts `WorkScheduleSystem.cs:14-18` (commuting is abstract) and GDD 3.4 (NPCs keep macro footprint-presence) | Matches the same lines; makes the existing `Abstract` branch the policy |
| Code cost | **M–L** (chunk graph + two-level A* + route-size model) | **S** (radius constant + predicate + explicit failure) |
| Fixes the measured failure? | Computes the route — the 74-minute walk remains | Removes the unsolvable request entirely; local walks already cost 25 expansions |
| Live-with cost | ~107 KB route per commuting NPC for the whole walk; route rendering; a new pathfinder API | Bounded route memory; long relocations have no visual path (intended) |
| Reversible? | **No** — it defines the pathfinder API, the route memory contract and the client's route surface | **Yes** — one predicate to lift, or add hierarchy for the one entity that needs it |
| Effort to be *wrong* | Carry a subsystem forever | Delete a check |

---

## 4. Cost to build, cost to live with

**Option A, to build:** one new domain component (chunk graph) whose inputs are derived, one two-level pathfinder,
one route-representation change (the current per-tile `Queue` is the wrong shape for a 13k-tile route), plus tests
for chunk severing and corridor stitching. **To live with:** every commuting NPC that crosses a locality holds a
multi-thousand-entry route for the duration of the walk; the tick loop dequeues from it (`MovementSystem.cs:52-64`);
and the client must be told about a route across chunks it is not streaming. The migration doc's own estimate for
this row is **M–L** (`world-scale-migration-32000.md:285`).

**Option B, to build:** a radius constant in `Genelife.Contracts`, a predicate in the request path, an explicit
resolution for a too-far target, and tests. Hours, not days, and it touches no generator, no snapshot, no schema.
**To live with:** NPCs visibly move only within their locality, and any long relocation is a presence change
(the existing `Abstract` semantics). The world is then **honest**: what the player can walk is what moves, and
what cannot be walked is not pretended to be walked. The route-memory and expansion costs shrink from "bounded
dead work" to "bounded *useful* work".

**The asymmetry that decides it:** Option A's failure is a subsystem you own forever; Option B's failure is a
predicate you delete or widen. Per the recoverability rule, the reversible option is the one to prefer.

---

## 5. What breaks if we defer (i.e. if phase 6 stays unruled)

Everything below is **true today** and is what the ruling is buying:

1. **A far player click is a silent no-op.** No route, no error, no state change beyond `HasTarget = false`
   (`PathfindingSystem.cs:47-56`). This is the one user-visible defect.
2. **Every shift start burns a full dead search.** `FindPath` exhausts its budget (measured: **8,193 expansions,
   22 ms**) to return `null`. With ≤32 requests/tick and a per-tick cap of 16,384 expansions
   (`PathfindingSystem.cs:34,44`), the *entire* pathfinding budget can be consumed by guarantees-to-fail work.
3. **Travel time reads as zero.** `TravelTicks` returns `0` for any building more than 4096 tiles away
   (`PlayerActionService.Actions.cs:1306,1313`), so any economics or UI that quotes travel duration is wrong for the
   whole city outside the first neighbourhood.
4. **Finality.** §5.5 of the migration doc lists this as the last open item; while it is open, movement work has no
   rule to build against, and the two options pull the client in different directions (A needs a route to render;
   B needs none).

**What does *not* break by deferring** (and the reason deferring is *safe*, not *free*): the economy, needs and
shifts are **presence-based** (`WorkScheduleSystem.cs:14-18,135-148`), so a failed animation changes nothing about
correctness. The 4096/8192 caps bound the wasted work. So deferring is *bounded*, not *dangerous* — but it leaves a
known-wrong movement model and a silent player bug in shipping code.

---

## 6. Cost of being wrong, per direction

- **Recommend B and later want visible cross-city travel:** widen or delete one predicate, and (if the player must
  *see* the walk) add hierarchy for the **single player entity** — additive, contained, reversible. The local rule
  is not a dead end; it is a floor.
- **Recommend A and the design stays local:** you keep a chunk graph, a two-level pathfinder and a route-memory
  contract permanently, so that a commute nobody can sit through becomes *computable*. You would **still** need the
  locality rule to keep routes bounded, so A does not replace B — it sits on top of it.

That asymmetry, more than the comparison table, is the recommendation.

---

## 7. Recommendation

**Adopt the local-movement rule for the simulation's population; do not build chunk-level pathing for NPCs.**

1. **Define "local" as a distance in the contract, not a size in game logic.** Put `LocalityRadiusTiles` beside
   `MapChunkProtocol.ChunkSize` (`Genelife.Contracts`) and derive it from the chunk (recommended band: **1–2 chunks
   = 64–128 tiles**). Rationale: at 3–4 tiles/s a 128-tile walk is 32–43 s (a sane errand), the current 4096-tile
   budget spans **64 chunks** (a city crossing — not a locality), and 64 keeps NPC route memory in the bytes.
2. **Keep 4096 / 8192 as a defence, not as the model.** A request beyond the radius must never enter the path queue;
   the existing caps stay to bound a buggy caller.
3. **Cross-locality relocation is the abstract branch that already exists** (`WorkScheduleSystem.cs:199-208`). Make
   it the declared policy for anything beyond the radius; visible walking is local.
4. **Report failure honestly.** A too-far player target returns an explicit resolution rather than the silent
   `HasTarget = false` — the one change the status quo's user-facing behaviour needs.
5. **Leave the player's long-range case open, bounded, and small** (§9 Q1): a single entity's route is cheap to make
   hierarchical *later* and is the only place hierarchy could ever pay; the recommendation is a **travel
   abstraction** for the player as well, because the measured 55–74-minute walk means nobody traverses this world on
   foot at any sane speed, and the chunk-streaming client already treats a far relocation as a viewport jump
   (`MapChunkProtocol` chunk requests — the same mechanism).
6. **Make the placement affinity (home near work) a separate card if it is wanted.** The local rule does not require
   it; the *visible* commute does. Today the zoned bands put them 13,320 tiles apart by construction
   (`MapGenerator.cs:283-303`), so "homes are near workplaces" is a placement policy, not a pathing fix — and
   bundling it into the pathing card is how the pathing card grows a district model it never scoped.

**What the implementing card is, in one line:** add a contract-owned locality radius and an explicit
too-far resolution to the request path, reuse the existing `Abstract` branch as the cross-locality policy, and drop
the 4096 cap back to being a backstop. **Out of scope for that card:** the chunk graph, two-level A*, the placement
affinity, any tick-budget tuning, and the player's long-range UX beyond the explicit error code.

---

## 8. Implementation surface for the recommended option

| # | Change | Where (`path:line`) | Why |
|---|---|---|---|
| 1 | `LocalityRadiusTiles` constant, owner `Genelife.Contracts` | next to `MapChunkProtocol.cs:37` | one shared distance, §4.4 discipline |
| 2 | Locality predicate on a path request | `MovementIndex.cs:23-27` and/or `PathfindingSystem.cs:36-45` | a far request must not become a walk |
| 3 | Explicit too-far resolution | `SimulationEngine.cs:1415` (`ApplyMoveIntent`), `PathfindingSystem.cs:47-56` | remove the silent no-op |
| 4 | Cross-locality = abstract | reuse `WorkScheduleSystem.cs:199-208` | policy, not new mechanism |
| 5 | Tests | `Genelife.Domain.Tests/Map/MovementTests.cs`, API intent tests | in-radius paths; out-of-radius rejected/abstracted; far-click returns a code |

---

## 9. Open questions only the owner can settle

Ranked, decisive first. (D-A is the *question*; these are its boundaries.)

- **Q1 (movement/design).** Is a **visible** cross-city walk ever a feature? If the player is expected to walk more
  than ~4096 tiles, the player alone needs hierarchy or a travel intent — and the recommendation is the travel
  abstraction. If not, the local rule covers the player too, and hierarchy is never built.
- **Q2 (mechanics).** What is the **locality radius** — 64, 128, or another multiple of the chunk — and does it
  live in the contract beside the chunk size?
- **Q3 (design/economy).** Must **homes and workplaces be co-located by placement** (a neighbourhood/district
  affinity), or is commuting purely abstract so visible movement is only local errands? Today's zoned bands
  (`MapGenerator.cs:283-303`) make them 13,320 tiles apart, so this is a real choice, not a default.
- **Q4 (wire/UX).** On a beyond-radius player move, does the client get a **`too_far` rejection** or an automatic
  travel abstraction? (This is the only user-visible behaviour the status quo breaks.)
- **Q5 (product).** Does the discovered **RoadSpacing = 24 / 1,774,224 lots** (§2) change D-C ("one world or many")?
  The zoned bands are currently the world's *only* spatial structure, so "district" is doing no work yet.

---

## Sources

Codebase claims are cited inline as `file:line` against `develop` @ `82b4e6b`. Companion documents:

[1] `docs/archive/world-scale-migration-32000.md` — §3.3 (`:143-150`, the migration row), §4.1–§4.4 (the
    streaming rules and the shared chunk constant), §5.2 (`:285`, the phase-6 row), §5.5, and D-A (`:341-343`).
[2] `docs/GDD/03-world-and-space.md` — §3.1–§3.3 and §3.5–§3.6 (the tile world, roads/lots, movement and presence,
    "where you are matters").
[3] `docs/GDD/10-risks-and-open-questions.md` — the world-size ruling listing.
[4] `docs/plans/roadmap-v6/02-lock-and-cadence-structure/tech/05-metrics-sampling-and-pathfinding-budget.md` —
    the pathfinding tick-budget context.
[5] Client repo `G:\dev\GeneLife.Desktop` — `scripts/Map/MapRle.cs`, `scripts/Map/MapTransport.cs` (snapshot
    transport; **no pathfinder client-side**, so movement is server-authoritative per GDD §3.5).

## Appendix A — the probe (reproducible)

The measurement in §1.2 is produced by a stdlib-only console probe that `ProjectReference`s `Genelife.Domain` and
calls the live placement and pathfinder code on `MapOptions.Default`. Nothing is mocked: it runs
`MapGenerator.Generate` → `WorldMap.Load` → `WorldMap.TryChooseAnchor` → `TilePathfinder.FindPath`.

```
dotnet run -c Release          # probe/pathing-probe.csproj, net10.0
```

Output (verbatim, 2026-11-29, `develop` @ `82b4e6b`):

```
Extent: 32000x32000, RoadSpacing(effective)= 24, MaxDimension=23
Generate() = 83 ms; lots = 1,774,224; spawns = 9
zone Residential lots         0..  739,259 (  739,260)  firstAnchor=(-15983,-15983) lastAnchor=(-2687,15961)  x-span=   13296  y-span=   31944
zone Commercial  lots   739,260..1,108,889 (  369,630)  firstAnchor=(-2663,-15983) lastAnchor=(3985,-23)  x-span=    6648  y-span=   15960
zone Education   lots 1,108,890..1,256,741 (  147,852)  firstAnchor=(3985,1) lastAnchor=(6649,-23)  x-span=    2664  y-span=     -24
zone Civic       lots 1,256,742..1,478,519 (  221,778)  firstAnchor=(6649,1) lastAnchor=(10633,15961)  x-span=    3984  y-span=   15960
zone Mixed       lots 1,478,520..1,774,223 (  295,704)  firstAnchor=(10657,-15983) lastAnchor=(15961,15961)  x-span=    5304  y-span=   31944

basic-property footprint = 13x13; office(10) footprint = 9x9
TryChooseAnchor(Residential,13x13) = (-15983,-15983)
TryChooseAnchor(Office,     9x9) = (-2663,-15983)
LIVE home#1 -> office#1 Manhattan = 13320 tiles
  vs MaxPathLength 4096         = 3.25x
  vs per-tick expansions 8192   = 1.63x

k-th placement   home-tile        office-tile      Manhattan
         1       (-15983,-15983)  (-2663,-15983)       13320
         2       (-15983,-15959)  (-2663,-15959)       13320
         3       (-15983,-15935)  (-2663,-15935)       13320
         4       (-15983,-15911)  (-2663,-15911)       13320
         5       (-15983,-15887)  (-2663,-15887)       13320
         6       (-15983,-15863)  (-2663,-15863)       13320

TilePathfinder.FindPath(home, office, maxLength=8192): NULL after 8,193 expansions in 22 ms
TilePathfinder.FindPath(home, next-lot, maxLength=4096): 24 tiles after 25 expansions in 0 ms
home->office Manhattan 13320 tiles / 3 tiles-per-second = 74.0 minutes of real-time walking (one way)
shift length = 75 ticks / 20 ticks-per-second = 3.75 seconds
```

The probe is a scratch artifact, not a repository deliverable (this PR is docs-only); its source and output are
attached to card `t_5717b2fc` so the numbers can be re-run rather than taken on trust.

## Appendix B — acceptance-criterion cross-check

- **Reads §3.3 and what it cites, and lands the phase-6 decision:** §1.1 cites §3.3's artefacts with `path:line`;
  §7 picks one option.
- **Trade-off stated concretely — build cost and live-with cost:** §3.3 (table), §4.
- **What breaks if we defer:** §5, each item measured or line-cited.
- **Which one I would pick:** §0 and §7 (the local-movement rule), with the bounded player exception in §9 Q1.
- **Sections 4 and 5 depth:** the doc carries a measured status quo, a code-defined implementation surface per
  option, a per-direction cost-of-being-wrong section, and an open-questions section.
- **Docs-only, targets `develop`, no re-opening of the extent:** one file under `docs/research/`, base `develop`;
  the extent is treated as given.
- **Not in scope and not done here:** no pathing change, no balance, no performance tuning, no placement change.
