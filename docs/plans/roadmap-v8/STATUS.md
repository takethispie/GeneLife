# Roadmap V8 — delivered state

Last updated: **2026-12-04**, rewritten against `GeneLife.Desktop` @ `48abcc6` (plus PR #104 on
`feat/jim/town-bell`). This records what is DELIVERED, per the roadmap convention. It is not release
sign-off.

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
| 01 | assembly & interaction spine | **DELIVERED** | `--verify-assembly` (+ negative controls), `--verify-camera`, canonical boot |
| 02 | genos surface | **PARTIAL** | `--verify-genos`, `--verify-genos-sheet` |
| 03 | live HUD | **PARTIAL** — one PR from delivered | `--verify-day-ribbon`, `--verify-bell` (PR #104), `--verify-loading`, `--verify-offline`, `--verify-hud` |
| 04 | interaction models | **PARTIAL** — 2 of 5 models | none for the dial, soma ring or dollhouse |
| 05 | interiors | **OPEN** | — |

### Track 01 — assembly & interaction spine — DELIVERED

| The track asked for | State | Evidence |
|---|---|---|
| one runnable client; one canonical scene, the other deleted or explicitly demoted | delivered | `project.godot:15` (`run/main_scene="res://scenes/Main.tscn"`); `scenes/CityMap.tscn` is booted only as the protocol fixture (`desktop-ci.yml:455`) |
| camera and input model: what pans, what zooms, what is bound | delivered | `project.godot:38` — `pan_left/right/up/down`, `zoom_in/out`, `zoom_preset_near/mid/far/whole`, `pan_drag`, `zoom_wheel_in/out`; `docs/camera-and-input-model.md`; `scripts/Camera/CameraController.cs:32` |
| the gate asserts the assembled app, not only the HUD | delivered | `scripts/AssemblyVerification.cs:38`; `--verify-assembly` (`desktop-ci.yml:313`); negative controls (`desktop-ci.yml:403` → `scripts/ci/negative-controls.sh`) |
| `godot --path .` opens a client with a visible HUD and a pan/zoom camera | delivered | canonical boot (`desktop-ci.yml:412`) requires the map-protocol self-test to pass and the log to carry **zero `ERROR:` lines** |

Not verified here: a human opening the windowed app. The gate is headless.

### Track 02 — genos surface — PARTIAL

| The track asked for | State | Evidence |
|---|---|---|
| render genoses, viewport-gated, at real density | delivered | `scripts/Map/GenosView.cs:51`; the zoom cull is asserted (`scripts/Map/GenosSelfTest.cs:135-145`); `--verify-genos` (`desktop-ci.yml:198`) |
| selection by click, survives a pan, cleared on empty ground | delivered | `scripts/Map/GenosSelfTest.cs:217-251`; live probe `scripts/Map/GenosSelectionProbe.cs:46` (needs a server, so it is not a CI gate) |
| the sheet: identity, home and workplace links | delivered | `scripts/hud/GenosSheet.cs:30` reads `GET /api/genoses/{id}` (`scripts/Genos/GenosReadClient.cs:102`) |
| the sheet: household composition | **not live** | the client reads `GET /api/family/genoses/{id}` (`scripts/Genos/GenosReadClient.cs:108`); that endpoint is **Admin**-only in the server (`Genelife.API/Endpoints/Wolverine/FamilyEndpoints.cs:38-39`), so a player token gets 403 and the sheet renders its stated absence |
| the sheet: structured cause lines | **not live** | the client reads `GET /api/causes/{id}` (`scripts/Genos/GenosReadClient.cs:105`); **Admin**-only (`Genelife.API/Endpoints/Wolverine/CauseEndpoints.cs:20-21`) |
| AC-5: no visible string from a server prose field | delivered | `--verify-genos-sheet`: a grep-style source assertion, a runtime enumeration and a DTO reflection check, each with a negative control (`scripts/hud/GenosSheetVerification.cs:18-39,64-65`) |
| the 5-entry cap, asserted | delivered | `scripts/hud/GenosSheetVerification.cs:73` (AC-3: the 5-entry cap) |
| the sheet's values equal a direct API read | delivered for identity, needs, money and links | the same gate, run with a server; the two 403 reads above are the exception |

**Why PARTIAL, precisely:** the sheet renders identity, needs, money and the home/workplace links
live, but *household composition* and *cause lines* cannot load for a player against the current
server. That is a server gap (below), not a client defect.

### Track 03 — live HUD — PARTIAL (one PR from delivered)

| The track asked for | State | Evidence |
|---|---|---|
| the day ribbon reads the server clock and advances with the tick | delivered | `scripts/hud/DayRibbon.cs:62`, `scripts/hud/WorldClockRead.cs`, `scripts/hud/GenosDayRead.cs`; `--verify-day-ribbon` (`desktop-ci.yml:274`); `docs/day-ribbon.md` |
| money and household panels fed from the server | delivered | the money row from `economy.householdCash` on the same read as the clock (`docs/godot-ui-spec.md` §5); `scripts/hud/HouseholdDrawer.cs:29` |
| the bell shows structured events, not prose | **in PR #104** | `scripts/hud/TownBell.cs:33`, `TownBellModel.cs`, `TownBellRead.cs`; `--verify-bell` (`desktop-ci.yml:294`); `docs/town-bell.md` |
| absence is a state (loading / refused / stale), asserted | delivered | the ribbon's and the bell's state lines; `--verify-loading` (`desktop-ci.yml:256`), `--verify-offline` (`:236`) |
| AC-1/2/3/6 stay MET | delivered | `--verify-hud` (`desktop-ci.yml:72`), still green with the bell in the tree (the bell adds no HUD check) |
| the 5-entry cap on every list surface | delivered | the sheet gate and the bell gate |

**Why PARTIAL:** the bell is the last surface and it is in PR #104, not on `develop`. When #104
merges, track 03 is DELIVERED.

**Correction to this track's scope:** the ribbon's shape changed after the roadmap was written. The
committed / scheduled / recorded lanes were replaced by the selected genos' own action timeline
(card `t_a03a7c56`, `docs/godot-ui-spec.md` §5.1), so the summary's "three layers" wording is
superseded — the ribbon is one timeline, and the server's `ScheduleStatus` lanes are no longer drawn.

### Track 04 — interaction models — PARTIAL (2 of 5)

The five models of `docs/godot-ui-spec.md` §7:

| # | Model | State | Evidence |
|---|---|---|---|
| (a) | intent dial | **OPEN** | no dial, no action catalogue read, no intent submit: no `Dial`/`Intent` symbol exists under `scripts/` |
| (b) | soma ring | **OPEN** | none |
| (c) | day ribbon | delivered | track 03 |
| (d) | town bell | PR #104 | track 03 |
| (e) | dollhouse interior | **OPEN** | none, and track 05 has no server contract either |
| AC-4b | refusal is a reason, not a boolean | **OPEN** | nothing renders a refusal: there is no action surface yet |

### Track 05 — interiors — OPEN

Nothing exists on either side: no `Interior`, `Room` or `Dollhouse` in the client, and no
`InteriorLocation` or `InteriorPlan` in the server (`grep -r "InteriorLocation\|InteriorPlan"` over
`Genelife.Contracts Genelife.Domain Genelife.API Genelife.Application` returns no hits).

The contract that would be built is already settled by `docs/research/building-interiors/`:
`05-contract-and-server.md` §3.1 (two nullable `GenosStatus` fields, carrying the interior location on
the existing snapshot) and §3.2 (a scoped, per-building `InteriorPlan`, never a per-building
broadcast). §3.1 also names the trap: `WorldSnapshotDelta.GenosesEqual` is a hand-written field list,
so a field added to `GenosStatus` but not to it never replicates and nothing fails to compile.

## Server gaps found while verifying the client

Neither is fixable in the client, and neither was faked there.

1. **The genos sheet's cause and household reads are Admin-only.** `GET /api/causes/{genosNetworkId}`
   (`CauseEndpoints.cs:20-21`) and `GET /api/family/genoses/{genosId}` (`FamilyEndpoints.cs:38-39`)
   require the `Admin` policy, while the sheet is a player surface. **Acceptance:** a `Player`-policy
   read serves a selected genos' structured causes and its household members under a stated scoping
   rule (own + household, or own + visible), with a test proving a non-owner read is refused and that
   no prose field rides the payload.
2. **The town bell digest carries a server sentence.** `windowLabel` is built as
   `$"last {window} ticks"` (`Genelife.API/Digest/TownBellDigestService.cs:114`) and rides
   `TownBellDigestDto` (`Genelife.Contracts/Dtos/TownBellDigest.cs:29`) — a play-surface DTO. The
   client does not render it (PR #104 mirrors no such field and proves it), but GDD ch.08 §8.5(2) says
   the server sends facts and the client owns the phrasing, so the field should go. **Acceptance:** the
   DTO carries `windowTicks` only (already present), the label is removed, and the digest's own tests
   assert no string-valued field on the payload.

## What this rewrite does NOT claim

- Windowed, human verification of the client. Every gate above is headless.
- Parity with the browser client. That client was deleted on 2026-12-03
  (`GDD/08-technical-architecture.md:30`), so "match the browser" is no longer a verifiable statement;
  `docs/godot-ui-spec.md` is the reference instead.
- Release sign-off. That is `docs/plans/release-roadmap-V8/README.md`'s flat checklist.

## Open defects carried into this roadmap

None of the 2026-11-29 defects survive. The assembly defect (`t_57a79f1d`) is closed by
`--verify-assembly` plus its negative controls, which is what would have caught it.
