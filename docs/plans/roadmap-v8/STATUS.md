# Roadmap V8 — delivered state

Last updated: **2026-12-05**, verified against `GeneLife.Desktop` @ `ed7b670` and `GeneLife` @ `0cbffab`.
This records what is DELIVERED, per the roadmap convention. It is not release sign-off. The previous
revision was `2026-12-04` @ `48abcc6`; every row that moved since names the PR that moved it and the count
its gate prints today, because a state claim without its evidence is the defect this file exists to stop.

## How to read this file

Every row names its evidence: a **gate** in `GeneLife.Desktop/.github/workflows/desktop-ci.yml`
(a gate exits non-zero on failure; the behavioural ones have negative controls that must make them
fail), a **file**, or a **commit/PR**. Verified by reading the client repository, not by trusting the
previous revision of this file.

| State | Means |
|---|---|
| **DELIVERED** | the track's scope exists in the client and a gate proves it, and that gate can fail. |
| **PARTIAL** | some scope ships and is gated; the rest is named in the track's table. |
| **OPEN** | none of the scope exists in the client. |

## Correction: the 2026-11-29 state is stale

The previous revision recorded:

> "**Two half-built scenes.** `scenes/Main.tscn` … has the HUD but no camera input;
> `scenes/CityMap.tscn` has the input but no HUD. No genos rendering anywhere. Card `t_57a79f1d`.
> Track 01."

That was true on 2026-11-29. It is not true at `48abcc6`. What replaced it:

| 2026-11-29 claim | Today | Evidence |
|---|---|---|
| two half-built scenes | ONE canonical scene, `res://scenes/Main.tscn`; `CityMap.tscn` demoted to the protocol self-test fixture | `project.godot:15`; `desktop-ci.yml:455` boots the fixture and states it "is NOT the client (no HUD)" |
| no camera input in the client | named, rebindable camera/input actions + a camera controller | `project.godot:38` (`[input]`); `scripts/Camera/CameraController.cs:32`; `--verify-camera` (`desktop-ci.yml:87`) |
| no genos rendering anywhere | a viewport-gated genos marker layer, with selection | `scripts/Map/GenosView.cs:51`, `scripts/Map/GenosPositions.cs`, `scripts/Map/GenosSelectionProbe.cs:46`; `--verify-genos` (`desktop-ci.yml:198`) |
| the assembled app is not gated | `--verify-assembly` boots the canonical scene and asserts map + HUD + camera input, with nine negative controls that must make it fail | `scripts/AssemblyVerification.cs:38`; `desktop-ci.yml:313`, `:403`; `scripts/ci/negative-controls.sh` |
| HUD gate is 60/60 | the same flag now reports **81/81** — the count grew with the HUD, the flag's meaning did not | `--verify-hud` output |

Track 01 is therefore not the fix any more: it is delivered and gated.

## Tracks

| # | Track | State | Gate(s) |
|---|---|---|---|
| 01 | assembly & interaction spine | **DELIVERED** | `--verify-assembly` (7, nine negative controls), `--verify-camera` (33), canonical boot |
| 02 | genos surface | **DELIVERED** | `--verify-genos` (45), `--verify-genos-sheet` (**49**, floor 43 → 49), `--verify-soma` (**41**) |
| 03 | live HUD | **DELIVERED** | `--verify-day-ribbon` (103), `--verify-bell` (**75**), `--verify-loading` (8), `--verify-offline` (8), `--verify-hud` (**81**) |
| 04 | interaction models | **DELIVERED** — 5 of 5 | `--verify-dial` (**47**), `--verify-soma` (**41**), `--verify-dollhouse` (**74**) |
| 05 | interiors | **DELIVERED** — one building, gated | `--verify-dollhouse` (**74**), `--verify-dollhouse-affordance` (**41**) |

### Track 01 — assembly & interaction spine — DELIVERED

| The track asked for | State | Evidence |
|---|---|---|
| one runnable client; one canonical scene, the other deleted or explicitly demoted | delivered | `project.godot:15` (`run/main_scene="res://scenes/Main.tscn"`); `scenes/CityMap.tscn` is booted only as the protocol fixture (`desktop-ci.yml:455`) |
| camera and input model: what pans, what zooms, what is bound | delivered | `project.godot:38` — `pan_left/right/up/down`, `zoom_in/out`, `zoom_preset_near/mid/far/whole`, `pan_drag`, `zoom_wheel_in/out`; `docs/camera-and-input-model.md`; `scripts/Camera/CameraController.cs:32` |
| the gate asserts the assembled app, not only the HUD | delivered | `scripts/AssemblyVerification.cs:38`; `--verify-assembly` (`desktop-ci.yml:313`); negative controls (`desktop-ci.yml:403` → `scripts/ci/negative-controls.sh`) |
| `godot --path .` opens a client with a visible HUD and a pan/zoom camera | delivered | canonical boot (`desktop-ci.yml:412`) requires the map-protocol self-test to pass and the log to carry **zero `ERROR:` lines** |

Not verified here: a human opening the windowed app. The gate is headless.

### Track 02 — genos surface — DELIVERED

| The track asked for | State | Evidence |
|---|---|---|
| render genoses, viewport-gated, at real density | delivered | `scripts/Map/GenosView.cs:51`; the zoom cull is asserted (`scripts/Map/GenosSelfTest.cs:135-145`); `--verify-genos` (`desktop-ci.yml:198`) |
| selection by click, survives a pan, cleared on empty ground | delivered | `scripts/Map/GenosSelfTest.cs:217-251`; live probe `scripts/Map/GenosSelectionProbe.cs:46` (needs a server, so it is not a CI gate) |
| the sheet: identity, home and workplace links | delivered | `scripts/hud/GenosSheet.cs:30` reads `GET /api/genoses/{id}` (`scripts/Genos/GenosReadClient.cs:102`) |
| the sheet: household composition | delivered | the client reads the player-policy `GET /api/family/genoses/{id}/household` (`scripts/Genos/GenosReadClient.cs:125`), served by `PlayerFamilyEndpoints.cs:26` with `PlayerHouseholdPolicy.Decide` as a pure Domain function (`GeneLife` #287, GLF-14) — member names and each member's cause lines, an empty list never a sentence; the `Admin` route (`FamilyEndpoints.cs:38-39`) is untouched |
| the sheet: structured cause lines (the genos' own CAUSES block) | delivered | `scripts/Genos/GenosCausesRoute.cs` picks the route from a **server-stated** identity (`/causes/me`'s own payload), never from the map selection: own genos → `GET /api/causes/me` (`CauseEndpoints.cs:28-31`, `Player`), someone else's → the admin route, where the 403 is the designed answer; client #149 (`ed7b670`, GLF-53). `--verify-genos-sheet` (**49**) asserts **which route was asked** through a path-recording transport, and **control 36** takes the admin route for the caller's own genos and fails naming it |
| AC-5: no visible string from a server prose field | delivered | `--verify-genos-sheet`: a grep-style source assertion, a runtime enumeration and a DTO reflection check, each with a negative control (`scripts/hud/GenosSheetVerification.cs:18-39,64-65`) |
| the 5-entry cap, asserted | delivered | `scripts/hud/GenosSheetVerification.cs:73` (AC-3: the 5-entry cap) |
| the sheet's values equal a direct API read | delivered for identity, needs, money, links, the household and the own causes | the same gate, run with a server |

**DELIVERED** since client #149 (`ed7b670`, GLF-53). The last gap was narrow and is worth one clause because
it was a *route* mistake rather than a missing read: the sheet asked the `Admin` causes route for the caller's
**own** genos and rendered the stated absence a 403 produces. It now asks `/api/causes/me`, and the gate fails
if the admin route is used for your own genos.

### Track 03 — live HUD — DELIVERED

| The track asked for | State | Evidence |
|---|---|---|
| the day ribbon reads the server clock and advances with the tick | delivered | `scripts/hud/DayRibbon.cs:62`, `scripts/hud/WorldClockRead.cs`, `scripts/hud/GenosDayRead.cs`; `--verify-day-ribbon` (`desktop-ci.yml:274`); `docs/day-ribbon.md` |
| money and household panels fed from the server | delivered | the money row from `economy.householdCash` on the same read as the clock (`docs/godot-ui-spec.md` §5); `scripts/hud/HouseholdDrawer.cs:29` |
| the bell shows structured events, not prose | delivered | `scripts/hud/TownBell.cs:33`, `TownBellModel.cs`, `TownBellRead.cs`; `--verify-bell` (`desktop-ci.yml:294`, **75**, control 10); `docs/town-bell.md` |
| absence is a state (loading / refused / stale), asserted | delivered | the ribbon's and the bell's state lines; `--verify-loading` (`desktop-ci.yml:256`), `--verify-offline` (`:236`) |
| AC-1/2/3/6 stay MET | delivered | `--verify-hud` (`desktop-ci.yml:72`), still green with the bell in the tree (the bell adds no HUD check) |
| the 5-entry cap on every list surface | delivered | the sheet gate and the bell gate |

**DELIVERED** since client #104 merged (`--verify-bell` **75**, control 10). The one server gap this track
opened — the digest's `windowLabel` sentence — is closed too: the field no longer exists server-side.

**Correction to this track's scope:** the ribbon's shape changed after the roadmap was written. The
committed / scheduled / recorded lanes were replaced by the selected genos' own action timeline
(card `t_a03a7c56`, `docs/godot-ui-spec.md` §5.1), so the summary's "three layers" wording is
superseded — the ribbon is one timeline, and the server's `ScheduleStatus` lanes are no longer drawn.

### Track 04 — interaction models — DELIVERED (5 of 5)

The five models of `docs/godot-ui-spec.md` §7:

| # | Model | State | Evidence |
|---|---|---|---|
| (a) | intent dial | **delivered** (`--verify-dial` **47**) | `scripts/hud/DialModel.cs`: one row per catalogue entry, cost and refusal rendered from codes, 38-code / 10-reason pin; client #128 (GLF-31) |
| (b) | soma ring | **delivered** (`--verify-soma` **41**) | `scripts/hud/SomaRing*.cs`; the sheet's first row holds the 72 × 72 block, portrait concentric at `ringRadius − Unit`, chips only past threshold (`docs/genos-sheet-portrait-spec.md`); #125, #132, #137 (GLF-38) |
| (c) | day ribbon | delivered | track 03 |
| (d) | town bell | delivered | track 03 |
| (e) | dollhouse interior | **delivered** (`--verify-dollhouse` **74**, `--verify-dollhouse-affordance` **41**) | track 05 |
| AC-4b | refusal is a reason, not a boolean | **delivered** | an unavailable tag carries the `refusal-reasons.json` label for its code and an unmapped code renders the skew state and re-requests (`DollhouseAffordanceVerification`), so no surface turns a refusal into a sentence or a silent disable |

### Track 05 — interiors — DELIVERED (one building, gated)

A player opens one building from the map and the dollhouse draws that plan's rooms and objects, the
dwelling's occupants head-first, and one tag per affordance the plan published — each tag's enabled or
refused state answered by the action catalogue, never by the client.

| The track asked for | State | Evidence |
|---|---|---|
| the server's plan read: one building, scoped, no schema change | delivered | `GET /api/map/buildings/{id}/plan` (`PlayerInteriorEndpoints.cs:40`) behind `InteriorPlanAccessPolicy`; a dwelling answers the renting household only and refuses `not_owner` otherwise; `GeneLife` #288 (GLF-7) |
| the pantry and the store shelf, published to a player | delivered | `InteriorPantryDto` / `InteriorShopDto` ride beside `specHash` and are never hashed (`GeneLife` #292, GLF-19) |
| the object tags that have a wire action | delivered | `eat-at` on a home's table while the larder can serve food, `buy` on a store's counter per stocked row (`GeneLife` #293, GLF-40); `read-stock`/`browse` stay client-rendered reads (`docs/track05-interiors-spec.md` §2.3) |
| rooms and objects closed and asserted | delivered | nine room types, thirteen object types, 117 bindings; `--verify-dollhouse` (**74**) fails on a missing, extra or misplaced binding |
| occupancy head-first, vacant as a state, nothing on a non-dwelling | delivered | the same gate |
| tag ⇒ catalogue parity and refusal as a reason | delivered | `--verify-dollhouse-affordance` (**41**), control 31 |
| choose a building and enter it from the map | delivered | client #143 (GLF-42); the door goes through the one action-commit path |
| tags are a mutable fact under a stable `specHash` | delivered | client #146 (GLF-49): the session row re-reads on the payload, not on the hash |

**Two things this track does not claim**, and going green must not drop them:

- **No live-server test of the opener.** Every dollhouse gate is headless against fixtures; no test has
  sent a real request to a running server and opened a building end to end. The wire path is designed and
  cased, not observed.
- **An unselected player is refused, not silently opened.** The map's E route submits
  `SelectedNetworkId ?? 0` (`scripts/CityMap.cs:1119`), so with no genos selected the server answers
  `not_owner` / `genos_not_found` rather than opening a building as a sentinel genos.

## Server gaps found while verifying the client

**1. CLOSED — both halves.** `GET /api/family/genoses/{genosId}` (`FamilyEndpoints.cs:38-39`) and
`GET /api/causes/{genosNetworkId}` (`CauseEndpoints.cs:20-21`) are `Admin`-only while the sheet is a player
surface, and both now have a player path that the client actually takes. Household:
`GET /api/family/genoses/{id}/household` (`PlayerFamilyEndpoints.cs:26`, `GeneLife` #287 / GLF-14), with
`PlayerHouseholdPolicy.Decide` as a pure Domain function so the rule runs in the `unit` gate and the endpoint
only maps it. Own causes: `GET /api/causes/me` (`CauseEndpoints.cs:28-31`, `Player`), chosen by
`scripts/Genos/GenosCausesRoute.cs` from a server-stated identity — client #149 (`ed7b670`, GLF-53) — with
`--verify-genos-sheet` (**49**) asserting which route was asked and **control 36** failing the gate if the
caller's own causes take the admin route. No existing player endpoint was widened and the admin routes stay
`Admin`-only: that is the operator surface by design, not a gap.

**2. CLOSED.** The town-bell digest's `windowLabel` (`$"last {window} ticks"`) no longer exists in the
server — `windowLabel` appears nowhere in `GeneLife` @ `cf616c1` — so the play-surface DTO carries the tick
count and no sentence. The client never rendered it.

*(For the convention of this file: a gap is recorded with its `file:line` and an acceptance sentence, and it
is closed in place with the evidence that closed it — never by deleting the paragraph.)*

## What this rewrite does NOT claim

- Windowed, human verification of the client. Every gate above is headless.
- Parity with the browser client. That client was deleted on 2026-12-03
  (`GDD/08-technical-architecture.md:30`), so "match the browser" is no longer a verifiable statement;
  `docs/godot-ui-spec.md` is the reference instead.
- A live-server walk of the dollhouse opener or of any gated surface: the gates are headless and the
  dollhouse's are fixture-driven (see track 05).
- A live-server exercise of the causes route: #149 proves *which route* the sheet asks, over a
  path-recording transport, and the route decision is read from source — the player policy itself was not
  walked end to end against a running server.
- Release sign-off. That is `docs/plans/release-roadmap-V8/README.md`'s flat checklist.

## Open defects carried into this roadmap

None of the 2026-11-29 defects survive. The assembly defect (`t_57a79f1d`) is closed by
`--verify-assembly` plus its negative controls, which is what would have caught it.
