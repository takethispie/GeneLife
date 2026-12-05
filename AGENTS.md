<!-- MEMANTO-MANAGED-SECTION -->
<!-- memanto-template-version: 1.1.0 -->
## MEMANTO - Long-term memory

This project uses Memanto for long-term memory across sessions. You MUST actively evaluate whether to use the `memanto` MCP tools (`recall`, `remember`) or CLI commands (identifying yourself with `--source genelife`) at every step.

### 1. WHEN TO RECALL (Search Context)
- **TASK INITIATION**: Starting a new feature, evaluating PR reviews, reviewing external code, or planning a refactor.
- **AMBIGUOUS REPAIR**: Facing a cryptic build failure, test failure, or environment bug.
- **UNSTATED PREFERENCE**: Choosing a library, pattern, or naming convention not explicitly specified.
- **EXPLICIT USER QUESTION**: The user asks to check memory, recall context, or asks "what did we decide?"

### 2. WHEN TO REMEMBER (Store Context)
- **PREFERENCE / INSTRUCTION**: The user states a code formatting style, library choice, or tool preference.
- **GOAL / COMMITMENT**: A target feature, roadmap deliverable, or sprint objective is established.
- **LEARNING / ERROR**: You extract a bug fix workaround, error post-mortem, or test failure insight.
- **DECISION / OBSERVATION**: You make an architectural decision, or record an API quirk / technical constraint.
- **FACT**: A key OS behavior, path layout, or tool version requirement is verified.

### 3. THE ABSTRACTION RULE (How to think about memory)
When you store a memory, ELEVATE IT TO A PRINCIPLE.
- **WRONG (Activity Log)**: "User told me to use functional components."
- **RIGHT (Universal Principle)**: "Exclusively use functional components for React UI."
Do not record the conversation. Record the universal rule.

### 4. THE DURABILITY TEST (What NOT to store)
Ask yourself: *"Will this generalized principle fundamentally change how I generate code for this user 3 months from now?"*
- **DO NOT STORE**: Step-by-step progress, routine bug fixes, UI tweaks, temporary code snippets, or literal chat summaries.

Just use the tools or commands; there's no need to mention memory checks in your text replies.

<!-- /MEMANTO-MANAGED-SECTION -->

<!-- MEMANTO-DYNAMIC-MEMORIES -->
<!-- /MEMANTO-DYNAMIC-MEMORIES -->

## Git workflow — pull requests required

`master` is reserved for the product owner: **never merge to `master`**, and never target it with a PR. All normal work lands on **`develop`**, the repo default.

- Branch off the latest `develop`: `<type>/<handle>/<slug>` (e.g. `fix/ricardo/admin-a11y-form-labels`); `type` ∈ feat | fix | test | docs | chore | perf | refactor. **The branch you PUSH must carry this name — MANDATORY.** Worktree and dispatcher defaults (`wt/t_<cardid>`, `worktree-*`, a bare `fix/...` with no handle) are not acceptable on a pushed branch: the name is how a PR is attributed and how the next reader finds its owner. If your worktree was created under a default name, rename before the first push — `git branch -m <type>/<handle>/<slug>` then `git push -u origin <same>` — and never push a second branch alongside it.
- **Commit as you go — checkpoints are MANDATORY.** Commit on your branch after each meaningful step, and at least every ~10 minutes, including work that does not build yet, and push it. A run that is killed, times out or is blocked loses every uncommitted file, and the next attempt redoes the whole investigation from zero — three consecutive runs of one card did exactly that. `wip:` messages are fine; the point is that the state survives. An empty branch after a long run reads as the task not being worked.
- Push the branch and open a PR **against `develop`**: `gh pr create --fill` (fill the PR template).
- **Name the ticket in the PR body.** A PR that implements a ticket names it — `docs/tickets/NNNN-<slug>.md` — in the body's "Why"; the PR is how the work is found, so a ticket referenced only in a commit message is lost. A PR without a ticket states what it is in one line: trivial work is recorded by its PR alone.
- **CI is not a merge gate here.** `develop` and `master` are both PR-protected, so a direct push is
  rejected — but the `develop` ruleset requires no status checks and `.github/workflows/ci.yml` is
  `disabled_manually` on purpose, so a missing, red or never-started check blocks nothing. A build must
  still be clean — `dotnet build GeneLife.sln`, 0 errors — and that is what a reviewer checks.
- **Integration suites are a local tool, not a gate** (PO ruling 2026-12-03: runnable locally, not
  mandatory — move fast until a first usable version). The `integration` job is gone (#253): CI only
  *compiles* the project (a build step in the `unit` job, so the suite cannot rot silently), never runs
  it — nothing will run it for you, so run it yourself (`dotnet run --project
  Genelife.Api.IntegrationTests/Genelife.Api.IntegrationTests.csproj`) when your change touches
  persistence, the API wire or a cross-layer contract.
- Merging is not your job: **@tech-leader merges into `develop`**, after reading the diff. Agents never
  merge their own PRs, and **only the product owner merges `master`**, by hand.
- **Work in your OWN worktree, never in the shared clone — MANDATORY.** `G:/dev/GeneLife` and `G:/dev/GeneLife.Desktop` are the primary checkouts that the team builds, measures and screenshots from. Editing them directly means: any agent that resets them to `develop` deletes your uncommitted work, and any build taken from them silently contains someone else's half-finished change. Create `../.worktrees/<card>` (or `../GeneLife-<handle>`) on your branch, work there, and leave the shared clone on `develop` and clean when you finish. A worker found editing the shared clone has its work moved to a worktree before it continues.
- After the merge, refresh your worktree: `git fetch origin && git rebase origin/develop`.

## Tests

Run test projects with `dotnet run`, never `dotnet test` — the .NET 10 SDK rejects the VSTest target:

```
dotnet run --project <test>.csproj --no-launch-profile -- <args>
```

The fast loop excludes the Scenario category; add `-trait- "Category=Scenario"` to the test arguments.

Full detail: `CONTRIBUTING.md`. Note: reviews are advisory in the current single-account setup — see that file for why.

