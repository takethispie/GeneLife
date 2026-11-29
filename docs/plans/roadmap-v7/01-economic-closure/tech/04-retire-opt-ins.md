# Retire the Opt-Ins

## Context

Two features have been configurable and unshipped for two roadmaps. Each is tested in neither state, so its cost is invisible and its risk unpriced:

- **`CohabitOnPairing`** — introduced in V4, carried through V5. The 30-year 200-genos comparison shows population 199 -> 219 and births 75 -> 83, but vacancy 17.7% -> 26.6% and overcrowded units 3 -> 9. It has been "pending economy/consumption recalibration" since V4.
- **Cadence staggering (`StaggerCadence`)** — introduced in V6, and now **ON by default** (the registry phase spread). The V6 Release re-measurement (2,000-genos gate p95 1.97 ms with offsets zeroed against 2.72 ms enabled, deltas within the repeat-to-repeat spread) was taken on `LoadHarness`, whose fixture has no `NetworkId`/`Wallet`, so the heavy monthly systems never ran there — and p95 cannot see a spike that is 1 tick in 100. Measured with `PopulationScalingHarnessTests` the 5k month-boundary tick was 56–62 ms against the 50 ms budget; the spread takes it to 2–20 ms and production overruns 3 → 0. The band shift once attributed to staggering was bisected to the consumption ordering (`5ddc300`).

An opt-in that outlives two roadmaps is unpriced risk. Either outcome — shipped or deleted — is acceptable. "Still opt-in" is not.

## Design

Resolve each on its own terms, and record the reason:

1. **Cadence staggering: resolved by defaulting it on, keeping the switch.** The switch is now the phase-spread toggle and is ON in production; `GENELIFE_STAGGER_CADENCE=0` selects the legacy all-on-the-boundary schedule for a measurement arm only. There is one production cadence behaviour. The measurement and the reasoning live in `roadmap-v6/IMPLEMENTATION.md` and `02-lock-and-cadence-structure/tech/03-cadence-phase-staggering.md`.
2. **`CohabitOnPairing`: ship it or delete it, on evidence.** If it ships, the vacancy and overcrowding numbers must first land inside band, which is economy work in this same track. If it is deleted, drop the recalibration and say so. Do not leave it as a switch that nobody has run in two roadmaps.
3. **Deletion is a real option.** A feature that has never been enabled in production ranks below the features that are; if the recalibration is not worth doing now, deleting the switch and keeping the branch history is the honest close.

## Tasks

- [x] Cadence staggering resolved: the spread is the default cadence behaviour and the harness environment switch (`GENELIFE_STAGGER_CADENCE`) selects the legacy arm only.
- [ ] Re-run the release tier after removal to confirm the single cadence behaviour is the measured-off behaviour and no band moved.
- [ ] Decide `CohabitOnPairing` on evidence: either bring vacancy and overcrowding inside band and enable it, or delete it and record why.
- [ ] If it is enabled, re-run the 30-year comparison and record the new numbers against the V4 baseline.
- [ ] Record both decisions, with reasons, in `../STATUS.md` and in the V4/V6 status pages that currently carry the opt-in note.

## Files

- `Genelife.Application/Services/SimulationEngine.cs`
- `Genelife.Domain/Housing/HousingOptions.cs` and the relationship options type carrying `CohabitOnPairing`
- `Genelife.Performance.Tests/Performance/LoadHarness.cs`
- `docs/plans/roadmap-v4/STATUS.md`, `docs/plans/roadmap-v6/STATUS.md`, `docs/plans/roadmap-v7/STATUS.md`

## Contracts

- Cadence behaviour: one production behaviour (the phase spread), with the harness switch selecting the legacy arm for measurement only; no band baseline moves.
- No "opt-in" marker survives in `docs/plans/` for either feature.
- If `CohabitOnPairing` is enabled, its vacancy and overcrowding figures are inside band before the switch defaults on.

## Acceptance

- Zero surviving opt-in markers for `CohabitOnPairing`; cadence staggering is resolved (default-on spread, measurement-only switch).
- The reason for each outcome is recorded where a reader will look, including which measurement decided it.
- The release tier and the balance bands are green after the changes.
