# chore(gate): a dispatched worker under a reviewer's profile can approve its own card (identity inheritance)

| | |
|---|---|
| ticket | `t_3b57485b` |
| owner | tech-leader |
| state | blocked |
| priority | 0 |
| opened | 1796331970 |
| kind | - |

> Moved out of the Hermes kanban board when the team retired it (2026-12-04).
> The body below is the card exactly as it stood; the trail after it is its comment history.

---

**Instruction:** close the last self-approval hole. `is_reviewer` correctly lets the tech-leader approve a tech-leader card (BOARD.md, review of last resort), but nothing stops a **dispatched worker that runs under the tech-leader profile** from approving its own work by inheriting the name. That happened on `t_66e00ee4` (2026-12-03): run 401 was `godot-dev` (review_requested), then run 402 ran with `profile=tech-leader` and posted `REVIEW-APPROVED df59956` on the card it had just produced. The gate saw a legitimate operator self-review.

**Do (auto_lander.py):** when evaluating a `REVIEW-APPROVED <sha>` comment authored by `X`, treat the marker as VOID if this card has any `task_runs` row whose `profile = X`. Rationale: the reviewer identity EXECUTED the work, so the reviewer is the producer - whatever the name says. Keep everything else as is:

- tech-leader approving a tech-leader card still allowed when NO run under that profile touched the card (the operator path this session actually uses: work done in a worktree by the operator, then reviewed and merged).
- an author outside REVIEWER_ALLOWLIST still void; empty author still never a reviewer; a run summary still never a marker.
- Emit the existing once-per-state `problem()` note, naming the run id and profile so the cause is visible rather than looking like 'no approval yet'.

**Selftest:** extend the fixture with `task_runs` rows carrying a `profile` column (it currently has only id/task_id/summary). Three controls:
1. card assigned to tech-leader WITH a run profile=tech-leader + a marker authored tech-leader -> NOT merged, note names the run.
2. same card, same marker, runs only under `main-dev` -> merged (operator review of work someone else produced).
3. marker authored by godot-dev on a card it ran itself -> still refused (existing behaviour must not regress).

**Acceptance:** `python scripts/auto_lander_selftest.py` -> 'All controls passed' with the new case; mutation-check it (stub the new guard out and watch control 1 go red); then `deploy_automation.py --deploy` + `--check`, and run the profile copy of the selftest too.

**Do NOT:** block the tech-leader from approving cards it did not run; change REVIEWER_ALLOWLIST membership; touch the required-check list.

**Worker rules:** own worktree, checkpoints, push, PR -> review -> stop, no self-approval marker. NOTE: this card is assigned to tech-leader and must NOT be released to the dispatcher - a worker would inherit the very identity this card is hardening. The operator does it in a worktree.

