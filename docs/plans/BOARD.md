# GeneLife team board — hermes-kanban

The team board is the **Hermes kanban** (`hermes kanban`): a durable, SQLite-backed
board shared across every profile, with real assignment, first-class dependencies,
and a dispatcher that runs cards as agent processes.

| | |
|---|---|
| **Board** | slug `genelife` — display name "GeneLife" |
| **Database** | `~/.hermes/kanban/boards/genelife/kanban.db` |
| **View it** | the **Kanban page in the Hermes desktop app**, or `hermes kanban list` |
| **Default workdir** | `G:\dev\GeneLife` — each card runs in its own worktree |

## What it changes

- **Assignment is a profile name** (`--assignee main-dev`), not a label or an
  `**Owner:**` line in the body.
- **Dependencies are first-class**: `hermes kanban link <parent> <child>`. A child
  stays in `todo` while its parents are open.
- **The dispatcher runs the cards.** A card in `ready` is spawned as a worker process
  for its assignee, in its own workspace; the worker reads the card, does the work and
  completes it. Cards in `blocked` never run.
- Statuses: `triage -> todo -> ready -> running -> review -> done`, plus `blocked` and `scheduled`.

## Driving it

| Want | Do |
|---|---|
| See the board | `hermes kanban list` (or `stats`, or the desktop Kanban page) |
| Read one card | `hermes kanban show <id>` |
| Add a card | `hermes kanban create "<title>" --assignee <profile> --body-file <file> --workspace worktree` |
| Assign / reassign | `hermes kanban assign <id> <profile>` |
| Park a card so it cannot run | create it with `--initial-status blocked` |
| Release it to the dispatcher | `hermes kanban unblock <id>` |
| Add a dependency | `hermes kanban link <parent> <child>` |
| Comment on a card | `hermes kanban comment <id> "..."` |
| Finish a card | `hermes kanban complete <id>` |

**On a dispatched card, agents use the `kanban_*` tools** (`kanban_show`,
`kanban_comment`, `kanban_complete`, `kanban_block`, `kanban_heartbeat`, ...) rather
than the CLI — the dispatcher injects them plus the worker lifecycle guidance.

**A card in `ready` costs a spawned agent.** Park work with `--initial-status blocked`
and release it deliberately; never leave a card `ready` unless it should run now.

## The workflow a card travels (and who does what)

```
ready -> running -> [PR opened] -> review -> done
                      worker      tech-leader   lander
```

1. **Worker.** Does the work on `<type>/<handle>/<slug>`, commits as it goes, pushes, opens
   the PR (`scripts/card_pr.py` writes the card<->PR link as data, not prose) and moves the card
   to **`review`**. It does NOT complete the card: nothing is `done` before its PR is in develop.
2. **Tech-leader.** Reads the diff, not just the checks, then **approves or requests changes**:

   ```
   hermes kanban comment <card> "REVIEW-APPROVED <full head sha> - <one line: what was checked>"
   hermes kanban request-changes <card> --reason "..."   # instead, when it is wrong
   ```

   The SHA matters: the approval authorises *that commit*. A later push is unapproved again.
3. **Auto-lander** (cron, 5 min). Merges only when ALL of these hold: card in `review`
   (or `done` — see below), PR open against `develop`, mergeable + CLEAN, **the two required checks**
   (`unit`, `admin-e2e`) green at the head, head unchanged since it was verified, **and a `REVIEW-APPROVED <head>`
   comment exists on the card**. It merges, records the landing, and `landed_apply.py` closes the
   card → `done`.

   **`done` is scanned too — a self-heal, not a bypass.** A card completed before its PR merged
   (three times in one day: sim #246, #248, client #91-adjacent) strands a green, approved PR:
   `done` is terminal and `reopen-review` refuses it. So the lander also considers `done` cards
   whose PR is still OPEN, through the *identical* gate above — it leaves the card `done`, records
   the landing, and a `done` card with an open PR and no approval comment is untouched and reported
   once. `blocked`/`todo`/`ready` are never merged.

   **The marker is a comment, never a run summary.** "Reviewed and approved at head <sha>" written
   into a run summary authorises nothing — on t_cadaca1e the summary claimed the approval while the
   card carried no `REVIEW-APPROVED` comment, so the gate would have waited forever. The lander
   reports that gap as a diagnostic instead of leaving it silent.

   **An approval comes from a reviewer, never from the card's own worker.** A `REVIEW-APPROVED`
   comment authored by the assignee of the card it approves is not an approval: on
   `t_ccdce799` the worker posted its own marker, text and all, and the gate would have
   honoured it. Until the lander checks the author, treat any such marker as void and
   re-review the diff yourself.

**Why the approval exists:** green checks prove the tests pass, never that the change is
right. A write-lock → read-lock switch passed all four checks and shipped a data race that
surfaced days later as a 500 on an unrelated PR. CI cannot see the question a reviewer asks:
*who else writes inside the region I just opened?*

**What is deliberately NOT a gate (PO ruling 2026-12-03).** The **integration** suite is a
**local-only tool**: the job was removed from `.github/workflows/ci.yml` entirely (#253), so CI
runs `unit` and `admin-e2e` and nothing else. It never withholds a merge: *"integration test MAY be run
locally but we don't consider them mandatory, we need to move fast until a first useable version
(roadmap versions are not releases)"*. Only `unit` and `admin-e2e` are required checks on
`develop`; the ruleset and the lander's `REQUIRED_CHECKS` list are two copies of that one gate and
must move together. Run it yourself before a PR that touches persistence, the API wire or a
cross-layer contract:

```bash
dotnet run --project Genelife.Api.IntegrationTests/Genelife.Api.IntegrationTests.csproj
```

(`dotnet test` is rejected by this SDK - always `dotnet run --project`.)

**Approval is not a formality, and it is not self-service.** A card is approved by the
tech-leader; the tech-leader's own cards are approved by the tech-leader too (a second pass
over the diff, marker and all), so nothing lands unread.

## Automation is versioned HERE, deployed to the profile

The scripts that run the board live in `scripts/` in this repo — the auto-lander that merges, the
queue applier that closes cards, the PR helper that opens them, the board library they share, and
their tests:

```
scripts/auto_lander.py            merges a review/done card whose PR is green AND approved
scripts/landed_apply.py           applies landed-queue.jsonl: review -> done
scripts/card_pr.py               opens the PR, writes branch_name, moves the card to review
scripts/board_link.py            the board/gh/hermes access every one of them shares
scripts/*_selftest.py            the controls; all of them must pass
scripts/deploy_automation.py     copies them into the profile that cron runs
```

Why the copy exists: cron runs **files**, not git. So `develop` is the source of truth and the
profile holds a deploy — and drift is a check, not a hope:

```bash
python scripts/deploy_automation.py --check    # exit 1 when the deployed copy is stale
python scripts/deploy_automation.py --deploy   # write develop's copies into the profile
```

Deploy after merging a change to any of those files. This is not decoration: the merge gate
(`REVIEW-APPROVED <head>`) used to exist only in `~/AppData/Local/hermes/profiles/tech-leader/`,
so a profile rebuild silently reverted the team to merging on green CI.

## Deleting a card is an operator action, and it is watched

A card can be **archived** by anyone — an archived card keeps its body, its comments and its
events, and `list --archived` still finds it. **Hard-deleting is different**: the board's delete
path removes the task row *and* every row that references it (`task_links`, `task_comments`,
`task_events`, `task_runs`), and it writes **no audit record at all**. After a delete there is
nothing left to read, nothing to restore, and no way to tell who ran it.

**Rule: nothing but an operator (the PO, or the tech-leader acting for the PO) hard-deletes a
card.** Agents — including every worker and every cron lane — archive; they never delete. A card
whose premise has died is archived with a comment saying why, so the finding survives the card.

**Why the rule needs a watcher and not just good intentions.** On 2026-12-03 two cards vanished
this way (`t_7ca233fb`, the P2 revision-wire design; `t_f7475eed`, the `ChunkTerrain.Dominant`
performance finding) and neither could be attributed to a process — no script under `scripts/`
deletes, and the board records nothing. Both had to be rebuilt from a session record by hand.

So a daily job (`scripts/kanban_backup.py`, cron, no agent) now does two things and delivers one line.
The versioned copy is in this repo; `deploy_automation.py`'s file list does not include it yet, so the
profile copy that cron actually runs is currently kept in step by hand — extending that list is the
fix, and until then a change to this script must be copied both ways:

- it snapshots the board with sqlite3's **online-backup API** (WAL-safe — copying `kanban.db`
  alone can catch a torn state), verifies `pragma integrity_check`, and keeps 14 copies under
  `~/AppData/Local/hermes/kanban/backups/`;
- it diffs the live task ids against the newest previous snapshot and prints
  `deleted task <id> | <status: title>` for every card that has disappeared.

A line in that job's output is a deletion to investigate: it is the only place the team can see
one. `KANBAN_BOARD_DB` and `KANBAN_BACKUP_DIR` override the paths, so the detector can be tested
against a copy instead of the live board (do that, not a real delete).

## History

This replaces two earlier boards: the git file `docs/plans/BOARD.json` (retired
2026-11-27) and a self-hosted Vikunja instance stood up the same day, then retired in
favour of this one. Shipped history from both remains in git, and the Vikunja cards were
dumped before that teardown.
