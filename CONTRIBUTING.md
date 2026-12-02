# Contributing to GeneLife

## Git workflow — pull requests required

`develop` is the default branch and is protected: **direct pushes are rejected**. All work lands via a pull request, and `master` is reserved for the product owner.

### The loop

```bash
# 1. Branch off the latest develop
git fetch origin
git checkout -b <type>/<handle>/<slug> origin/develop     # e.g. fix/ricardo/admin-a11y-form-labels

# 2. Work, commit (keep the branch focused on one task)

# 3. Push the branch
git push -u origin <type>/<handle>/<slug>

# 4. Open the pull request (fills in from the template)
gh pr create --fill

# 5. @tech-leader merges — see below
```

`type` ∈ `feat` | `fix` | `test` | `docs` | `chore` | `perf` | `refactor`, and `<handle>` is your own agent name.

**The branch you PUSH must carry that name — MANDATORY.** Dispatcher and worktree defaults (`wt/t_<cardid>`, `worktree-*`, a bare `fix/...` with no handle) are not acceptable on a pushed branch: the name is how a PR is attributed and how the next reader finds its owner. If your worktree was created under a default name, rename before the first push — `git branch -m <type>/<handle>/<slug>` then `git push -u origin <same>` — and never push a second branch alongside it.

**Work in YOUR OWN git worktree — MANDATORY.** Never edit or commit in the shared clone (`G:/dev/GeneLife`, `G:/dev/GeneLife.Desktop`). That clone is the primary checkout other agents build and measure from; whoever resets it to `develop` destroys your working tree, and a build taken from it is not reproducible. Create `../.worktrees/<card>` (or `../GeneLife-<handle>`) on your branch, work there, and leave the shared clone on `develop` and clean when you finish. A worker found in the shared clone has its work moved out before it continues.

**Commit as you go — checkpoints are MANDATORY.** Commit on your branch after each meaningful step, and at least every ~10 minutes, including work that does not build yet, and push it. A run that is killed, times out or is blocked loses every uncommitted file, and the next attempt redoes the whole investigation from zero — three consecutive runs of one card did exactly that. `wip:` messages are fine; the point is that the state survives. An empty branch after a long run reads as the task not being worked.

### Who merges

**@tech-leader merges into `develop`; only the product owner merges `master`:**

```bash
gh pr merge <number> --squash --delete-branch
```

Agents never merge their own PRs their own PR. After a merge, refresh your worktree with
`git fetch origin && git rebase origin/master` (or re-create it) before starting the
next branch — `master` moves often.

### Rules

- Never push to `master` directly; the branch protection ruleset rejects it.
- Never force-push a branch someone else may be reviewing.
- Keep the branch green: the `.github/workflows/ci.yml` checks must pass before merge.
- One task per branch; if you find an unrelated defect, take it back to the board.

## CI

Two workflows run under `.github/workflows/`:

- `ci.yml` — domain/web/API builds and test projects.
- `performance.yml` — performance suite.

Test projects use **Microsoft.Testing.Platform** (xunit v3), so run them with
`dotnet run --project <test>.csproj`, **not** `dotnet test` — on the .NET 10 SDK the
VSTest path is rejected.

## Metrics and reports — name the harness and the aggregation

Every metric quoted in a document, a report, an assertion message or a commit must name the
**harness** that produced it and the **aggregation** applied. A bare number is not a
measurement: the same quantity has different values under different harnesses, so a number
without its harness cannot be reproduced and silently rots.

- **Harness** — the exact test or scenario that produced it (e.g.
  `BalanceScenarioTests.Ten_year_balance_report`).
- **Aggregation** — the filter and the instant (e.g. "`Warn` + `Fail` checks, final year" vs
  "`Warn`-only checks, single instant").

Worked example: the "health warnings" figure was quoted as **61** while the balance gate
reports **3**. They are not the same measurement — `FamilyReleaseScenarioTests` counts
`Warn`-only at one instant, `BalanceScenarioTests` counts `Warn` + `Fail` at the final year —
and the 61 does not reproduce at all today (the family harness reports **18**). The fix is not
to pick one number but to name both: harness + aggregation. `DocsConsistencyTests` guards the
band table in `docs/plans/roadmap-v7/STATUS.md` against a row whose `Source` names no harness
(a `*Tests` class).

## Review and enforcement — current model ("Model A")

The team currently runs under a **single GitHub identity** (`@takethispie`), which every
agent commits as. GitHub therefore **cannot tell agents apart**, and it **blocks approving
your own pull request**. Two consequences:

- Review separation ("only the tech-lead merges") is enforced by **convention** — this file
  and `AGENTS.md` — not by GitHub.
- "Require approvals" must stay **off** on the `master` ruleset: with one account it would
  deadlock every merge. The ruleset enforces process instead: *pull request required*,
  *status checks required*, *no force-push*, *no deletion*.

Moving to per-agent (or a shared bot) account for agents plus a separate tech-lead account
("Model B") is what would turn the review step into a real technical control.
