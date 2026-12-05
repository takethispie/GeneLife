# A fresh town has no jobs: no office can be sited at the product extent

**Status:** open
**PR:** —

## Context

Create a world at the product extent (16 000², seed 1, 300 genoses) and the town comes out with
**no employers at all** — 0 companies, 0 postings, 0 seats and 0 employed — so every worker it
generates is a job seeker with nowhere to apply. The company is not failing to spawn: it is failing
to be *sited*. `PopulationGenerator.EnsureCompanies` passes each company a home anchor taken from
`HomeAnchors()` and `CompanyRepository.Add` sites the headquarters with
`BuildingPlacementService.TryPlaceNear`, a ring search outward from that anchor up to
`HeadquartersSearchRadius` — `PlayerOnboarding.WalkBudgetTiles / 8`, i.e. **64 tiles**. On the
product extent the road network is settlement-confined, so inside that 64-tile circle the lots a
house does not already occupy have no road frontage an office can take; every candidate tile fails
`CanPlace`, `TryPlaceNear` returns `NoAvailableLot`, `Add` throws, and `EnsureCompanies` catches the
throw and skips the company (its health-check line reads "`N` could not be sited and were skipped").
This is pre-existing and unrelated to the cold-generation performance work: it is not a regression,
the optimisations only made it visible by making the world measurable, and it was deliberately left
unfixed there because fixing it *moves the generated world* — siting an office changes placements,
households, seats and the seed's whole population. The ticket itself was filed in #330, which filed it
only and does not implement it. A fresh town has no jobs until it is fixed.

## Acceptance

- A fresh world at the product extent sites its offices: 0 companies is no longer the outcome, and
  postings and seats exist because of it.
- The work population of that world is employed — workers are hired against the sites the fix
  creates, not silently left as job seekers.
- No company is skipped: the generation health check reports zero "could not be sited and were
  skipped", or states why a specific one legitimately could not be sited.
- An office sited for a home anchor is still within the walk budget used to place it
  (`PlayerOnboarding.WalkBudgetTiles`), so colocation (the reason the anchor is passed at all) holds.
- The pinned population digest in `Genelife.Domain.Tests/Admin/PopulationGenerationGoldenTests.cs`
  is re-pinned **deliberately, in the same PR as the fix**, with the old and the new digest both
  named; this is expected, because the fix moves the world. Re-pinning it in a different PR, or
  loosening the assertion to a count, does not satisfy this ticket.
- The existing map digests in `MapGenerationGoldenTests` stay unchanged unless the fix genuinely
  touches map generation, in which case that re-pin is deliberate and lands in the same PR.

## References

- `docs/plans/world-creation-performance.md` — the cold-generation measurement that surfaced the
  defect ("The defect this measurement found (not fixed here)"), with the phase timings that show
  the ring search itself is what exhausts.
- `Genelife.Domain.Tests/Admin/PopulationGenerationGoldenTests.cs` — the pinned population digest
  and the one-paragraph statement of the defect; it pins the zero on purpose so the fix re-pins it.
