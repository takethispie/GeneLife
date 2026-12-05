## What

<!-- One or two sentences: what does this change? -->

## Why

<!-- The ticket this closes (docs/tickets/) or the bug it fixes. For direction only, see
     docs/plans/ROADMAP.md — a roadmap is not a work item and a ticket never cites one. -->

## Verification

<!-- The exact commands you ran and what they returned. Not "tested locally". -->
- `dotnet build GeneLife.sln -c Release` → ___ errors
- Tests: ___ (note: run test projects with `dotnet run --project <csproj>`, not `dotnet test`)
- Other evidence (browser check, screenshot path, perf numbers):

## Checklist

- [ ] Branched off latest `develop` — did **not** commit directly to `develop`
- [ ] Branch name follows `<type>/<handle>/<slug>`
- [ ] Rebased on current `develop` before opening this PR
- [ ] Second reader approved the diff at a head SHA (CI is **not** a merge gate here —
      `.github/workflows/ci.yml` is `disabled_manually`)
- [ ] Ticket / task referenced in "Why"
- [ ] Merged only by @tech-leader
