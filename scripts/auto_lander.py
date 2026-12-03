#!/usr/bin/env python3
"""Auto-lander: merge the PR of any card waiting to land (in `review`, or legacy `done`).

Why this exists
---------------
The board's completion contract (`--completion-contract <OWNER/REPO>`) makes a worker prove it
published a PR whose *required* CI checks passed at the exact head SHA — so a card can no longer
close on a local-only commit. But the gate verifies a PR, it never merges one, and the review lane's
`sdlc-review` skill explicitly never merges either (its verdicts are complete / request_changes /
block). So a card could sit `done` with its work unlanded, and that happened on every card until
the Tech Leader merged each one by hand. This script is that step, automated.

The state machine, inverted
---------------------------
`done` used to be applied by the worker, BEFORE any merge, and this script then hunted for a PR
"owned" by a done card - which is why the association had to be reverse-engineered from prose at
all. Now: the worker opens the PR and hands the card to `review` (`card_pr.py` does both), this
lander merges once checks are green AND the card is in review, and `done` is applied AFTER the
merge by `landed_apply.py` through `landed-queue.jsonl`. `done` cards are still accepted so the
existing board and any worker that has not been updated keep landing.

**Merge requires a REVIEWER APPROVAL** (`REVIEW-APPROVED <head-sha>`, a comment on the card
written by a reviewer - never by the card's own worker; see REVIEWER_ALLOWLIST / is_reviewer()).
`review` is not "CI is green": it is "the diff has been read". A
green run proves the tests pass, never that the change is right - a write-lock -> read-lock
switch (t_7a31c312) passed all four checks and shipped a data race that surfaced later, as a
500 on an unrelated PR. The marker pins the SHA it reviewed, exactly like the gate receipt, so
an approval of commit A never lands commit B.

What it does, per tick
----------------------
1. Reads the board DB (read-only) for cards that are `review` (the new workflow: PR open, waiting
   on the merger) or `done`, and links each to its PR. `done` is scanned DELIBERATELY, not only for
   legacy cards: a worker that completes its card before the PR merges (sim #246, sim #248, client
   #91-adjacent - three times in one day) leaves a green, approved PR behind, and `done` is terminal
   (`hermes kanban reopen-review` refuses it), so this self-heal is the only automation that can
   still land it. The STATUS widens the SCAN; it is not a merge criterion. A `done` card goes
   through the identical gate as a `review` one, and one whose PR is open with no approval comment
   is left untouched and reported once, like every other blocked PR.
2. Re-checks each PR against GitHub: still OPEN, MERGEABLE, merge state CLEAN, and its head SHA
   still the one the gate verified (so a green from an older commit never lands).
3. Merges it with the repo's convention (`--squash --delete-branch`) and appends the landing to
   `landed-queue.jsonl` - this script must not mutate the board, so that file is the seam that
   `landed_apply.py` drains on the board's next tick to apply `review -> done`.
4. Re-evaluates every PR it ONCE reported as card-free. Reporting is a notification, not a verdict:
   a worker opens its PR and completes the card a minute later, so "no owning done card" is true at
   report time and false on every later tick. It used to be terminal, and four green, reviewed PRs
   (#160, #29, #28, #25) sat unmerged, silently, until a human asked for status.
5. Associates a card with a PR by the EXACT `branch_name` column first - a column, not a regex.
   The guards that caught real bugs stay as DEFENCES, not as the mechanism: a PR title naming a
   DIFFERENT card vetoes a branch match, a PR may only belong to a card in its own repo, and a PR
   body speaks only for a title-less PR. Free text ("PR #84") is the last resort it always should
   have been. A PR whose branch matches no card is reported ONCE as `unlinked PR` and is never
   attached to a guessed card.
6. Reports a `review`/`done` card whose PR is still OPEN after N hours
   (AUTO_LANDER_STALE_HOURS, default 6), and a card sitting in `review` whose required checks are
   not green - the review lane waiting on CI rather than on a person.
7. Prints a summary ONLY when it actually did something — empty stdout means the cron job stays
   silent, which is the intended steady state.

Safety
------
- Never merges a card that is not `review`/`done`, nor one whose link is only a prose guess.
- Never merges when the head drifted since verification, or when checks are pending/failing, or
  when the only REVIEW-APPROVED marker for that head was written by the card's own assignee.
- Report-once bookkeeping for problems, so a stuck PR doesn't repeat every tick.
- Read-only on the board DB: card state is changed only through the `hermes`/`gh` CLIs.
- `done` is never applied here. The merge is recorded in `landed-queue.jsonl` and
  `landed_apply.py` closes the card, so a card is never done before its PR is in develop. A card
  that is ALREADY done is recorded in the queue and left alone (`landed_apply.py` treats
  `already done` as applied), so self-healing neither reopens nor fails it.
- A run summary is evidence of NOTHING. The marker that authorises a merge is a `REVIEW-APPROVED
  <sha>` COMMENT on the card, because that is the only thing on the board a reviewer can be held
  to. A card whose latest run summary claims an approval it does not carry is REPORTED as a
  diagnostic and never merged on the strength of the prose.
"""

from __future__ import annotations

import datetime
import json
import os
import re
import shutil
import sqlite3
import subprocess
import sys
from pathlib import Path

# Per-repo required checks, keyed by "owner/repo" as it appears in a PR URL.
#
# GeneLife is PUBLIC, so its ruleset ('pr-protected-branches') makes the completion gate verify its four
# checks by itself. GeneLife.Desktop is PRIVATE AND MUST STAY PRIVATE (PO, 2026-11-28), and on this
# GitHub plan a private repo can have neither branch protection nor repository rulesets - so the gate's
# required set there is EMPTY and it cannot prove CI at all. This lander therefore verifies the checks
# itself, for EVERY repo, right before merging. A repo with no entry here is refused, not merged.
REQUIRED_CHECKS: dict[str, list[str]] = {
    # 'client' is GONE (t_c1d43b53/PR #236 decommissioned the browser game client, its CI job and
    # its required check). Keeping it here made EVERY sim PR report "required checks not green:
    # client=missing" and the lander silently refused to merge anything - this list is a second copy
    # of the develop ruleset, and the two must move together.
    # PO RULING 2026-12-03: integration suites are NOT a merge gate — "integration test MAY be
    # run locally but we don't consider them mandatory; we need to move fast until a first
    # usable version (roadmap versions are not releases)". The job still runs in CI as ADVISORY
    # signal; it is simply absent from this list, so it cannot withhold a merge.
    "takethispie/GeneLife": ["unit", "admin-e2e"],
    "takethispie/GeneLife.Desktop": ["build", "runtime"],
}

# Repos where the completion gate CANNOT produce a passing receipt, by design, and where this lander
# is therefore the only gate. GeneLife.Desktop is PRIVATE and stays private (PO, 2026-11-28); on this
# GitHub plan a private repo has neither branch protection nor rulesets, so the gate's read of
# /repos/{repo}/rules/branches/{branch} returns 403 and it fails with classification 'auth' before it
# can evaluate any check - whichever profile owns the card. For these repos an 'auth' receipt is
# expected rather than a failure, and the check verification below is what actually decides the merge.
GATE_BLIND: set[str] = {"takethispie/GeneLife.Desktop"}

# Link sources that justify landing a card whose gate receipt is not ok. Each of them still has to
# pass the full check/base/SHA verification below; none of them is a merge criterion of its own.
LINK_SOURCES = {"comment", "pr-body", "pr-title", "branch", "reported"}

# '101' -> ['takethispie/GeneLife.Desktop'], rebuilt each run from the state file: every URL this
# lander has already seen (merged, missing, reported). A PR that has been merged is no longer OPEN,
# so the open-PR index alone loses the evidence of which repo a bare "PR #N" belonged to and the
# heuristic default takes over - which is how a just-merged client card produced a "no such PR"
# problem line on every later tick, against the simulation's unrelated #N.
KNOWN_REPOS: dict[str, list[str]] = {}

# url -> the PR's OWN title, filled from every `gh pr list` this tick. Used only to NAME a PR
# correctly in a report line; never an association source.
PR_TITLES: dict[str, str] = {}

# (task_id, title, pr_url, pr_head_branch, card_branch) for every done card whose PROSE names a PR
# that is NOT on the card's own branch. Association must be stated, not inferred: a mismatch is
# reported and the PR is NOT adopted. Cleared and refilled on every candidates() call.
MISMATCHES: list[tuple[str, str, str, str, str]] = []

# (task_id, card title, pr_url, [card ids the PR title names]) for every card whose branch_name
# matched a PR whose title claims a DIFFERENT card. The branch column says "mine", the PR says
# "not yours": the structured evidence disagrees, so the match is REFUSED and reported, never
# resolved by picking whichever side suits the lander.
CONFLICTS: list[tuple[str, str, str, list[str]]] = []

# (task_id, card title, pr_url, pr_head_branch, card_branch) for every card CLAIMED through its PR
# title even though its `branch_name` names no open PR head. That is the dispatcher's synthesised
# `<type>/<agent>/<truncated-slug>` stamp: the worker pushed its own branch (card_pr.py) and the
# column was never rewritten, so the branch says nothing about ownership while the title says
# everything. The claim is kept (the title is a stated claim) but the disagreement is REPORTED, so a
# stale column is visible instead of silently vetoing a green, approved PR (Desktop #88).
STALE_BRANCH_CLAIMS: list[tuple[str, str, str, str, str]] = []


def repo_of(pr_url: str) -> str | None:
    """'owner/repo' from a PR URL, or None if it does not parse."""
    m = re.match(r"https://github\.com/([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)/pull/\d+", str(pr_url))
    return m.group(1) if m else None


def repo_of_card(workspace_path: str | None, branch_name: str | None = None,
                 body: str | None = None) -> str | None:
    """The repo a CARD's pull request belongs to, or None when the card gives no evidence.

    A bare "PR #16" is ambiguous across repos: a number is unique only WITHIN a repo, and both the
    simulation and the private client number their PRs from 1. Resolving the number against a fixed
    repo therefore mis-targets every card on the other one - the sim's PR 16 is 'Remove Ionic',
    merged in 2023, so a Desktop card reporting "PR #16" would be checked against the wrong repo and
    silently never land. Order of resolution: an explicit 'repo: owner/name' hint in the card body,
    then the card's workspace path or branch name.

    There is NO default. Returning the simulation repo as a guess is how a Desktop card dispatched
    into a scratch workspace (`...\\kanban\\boards\\genelife\\workspaces\\t_<id>`, which names no repo)
    was read as a SIM card: the lander's same-repo guard then refused its real Desktop PR and the PR
    read as card-free forever (Desktop #88, 2 Dec 2026). None means "unknown", and the guards treat
    unknown as "do not veto" - a stated claim (PR title / body / branch) decides.
    """
    m = re.search(r"\brepo\s*:\s*([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)", str(body or ""))
    if m and m.group(1) in REQUIRED_CHECKS:
        return m.group(1)
    hay = f"{workspace_path or ''} {branch_name or ''}"
    # Longest repo short-name first, so 'GeneLife.Desktop' wins over its prefix 'GeneLife'.
    for repo in sorted(REQUIRED_CHECKS, key=len, reverse=True):
        short = repo.split("/", 1)[1]
        if short and short in hay:
            return repo
    return None


def repo_for_task(task_id: str, comment_text: str = "") -> str | None:
    """repo_of_card() for a task id, reading the card's own row AND its comments.

    Deliberately separate from the candidates() SQL so the number->URL step needs no extra columns
    threaded through the comment loop: the card row is read only for the few candidates that report a
    bare number rather than a URL.

    The card's OWN comments are scanned too. The lander's own success note ("Auto-landed: merged
    PR #N ...") carries a BARE number with no repo hint, and on the next tick it is the LATEST
    comment on the card - so resolving it against the fixed default (the simulation repo) built a
    URL for a PR number that never existed there ("Could not resolve to a PullRequest with the
    number of N") and reported a just-merged card as unreadable on every subsequent tick, while the
    real merged key (the card's own repo) never matched. A full PR URL already on the card - the
    worker's own report - names the card's repo unambiguously, so it is preferred over the heuristics.
    """
    ws = branch = body = None
    comments: list[str] = []
    if BOARD_DB.exists():
        try:
            con = sqlite3.connect(f"file:{BOARD_DB}?mode=ro", uri=True)
            try:
                row = con.execute(
                    "SELECT workspace_path, branch_name, body FROM tasks WHERE id = ?", (task_id,)
                ).fetchone()
                if row:
                    ws, branch, body = row[0], row[1], row[2]
                comments = [str(r[0] or "") for r in
                            con.execute("SELECT body FROM task_comments WHERE task_id = ? "
                                        "ORDER BY id", (task_id,))]
            finally:
                con.close()
        except Exception:
            pass
    all_text = "\n".join([body or "", comment_text or ""] + comments)
    m = PR_URL_RE.search(all_text)
    if m and repo_of(m.group(0)) in REQUIRED_CHECKS:
        return repo_of(m.group(0))
    return repo_of_card(ws, branch, all_text)


def verify_checks(gh: str, pr_url: str) -> tuple[bool, str]:
    """Are the repo's required checks green on this PR? Fails closed for an unknown repo.

    The gate's receipt is not sufficient here: it only knows the checks a repo declares as required,
    and a private repo without protection declares none, so its receipt can be "ok" with no CI at all.
    """
    repo = repo_of(pr_url)
    required = REQUIRED_CHECKS.get(repo or "")
    if not required:
        return False, f"no required-check policy for '{repo}'; refusing to auto-merge unchecked"
    res = run([gh, "pr", "checks", pr_url, "--json", "name,state"])
    if res.returncode != 0:
        return False, f"could not read checks ({(res.stderr or res.stdout or '').strip()[:80]})"
    try:
        rows = json.loads(res.stdout)
    except Exception:
        return False, "could not parse check results"
    seen: dict[str, list[str]] = {}
    for row in rows:
        seen.setdefault(str(row.get("name", "")), []).append(str(row.get("state", "")).upper())
    bad = []
    for name in required:
        states = seen.get(name)
        if not states:
            bad.append(f"{name}=missing")
        elif any(s != "SUCCESS" for s in states):  # only SUCCESS counts; skip/neutral is not proof
            bad.append(f"{name}={'/'.join(sorted(set(states)))}")
    if bad:
        return False, "required checks not green: " + ", ".join(bad)
    return True, "required checks green: " + ", ".join(required)


def verify_no_stale_deletions(gh: str, pr_url: str) -> tuple[bool, str]:
    """A PR whose base is behind the target may not delete files the target still has.

    A worker that cuts its branch a minute before someone else lands a commit produces a diff whose
    context predates that commit, so the PR DELETES the new file while every check stays green and
    the PR reads CLEAN/MERGEABLE. That happened on 2026-12-03: t_8710f338 was cut one minute before
    PR #257 landed and its diff dropped `BuildingFloors.cs` (48 lines) plus its 196-line test.

    Deleting a file is a legitimate change - so the rule only bites when the branch is BEHIND:
    rebase, then delete. A rebased branch has `merge_base == base`, and is left alone.

    Fails closed when a deleting PR's staleness cannot be determined (a refusal that says which call
    failed is better than a merge nobody checked). A PR that deletes nothing costs one call.
    """
    repo = repo_of(pr_url)
    if not repo:
        return False, f"no repo for {pr_url}; refusing to merge an unchecked diff"
    res = run([gh, "pr", "view", pr_url, "--json", "files,baseRefName,headRefName"])
    if res.returncode != 0:
        return False, f"could not read files ({(res.stderr or res.stdout or '').strip()[:80]})"
    try:
        row = json.loads(res.stdout)
    except Exception:
        return False, "could not parse the PR's file list"
    deleted = [str(f.get("path", "")) for f in (row.get("files") or [])
               if str(f.get("changeType", "")).upper() in ("DELETED", "REMOVED")]
    if not deleted:
        return True, "the PR deletes nothing"
    base = str(row.get("baseRefName") or "develop")
    head = str(row.get("headRefName") or "")
    cmp_res = run([gh, "api", f"repos/{repo}/compare/{base}...{head}"])
    if cmp_res.returncode != 0:
        return False, (f"deletes {len(deleted)} file(s) and its base could not be compared "
                       f"({(cmp_res.stderr or cmp_res.stdout or '').strip()[:80]}); refusing")
    try:
        cmp_row = json.loads(cmp_res.stdout)
        merge_base = str((cmp_row.get("merge_base_commit") or {}).get("sha") or "")
        base_tip = str((cmp_row.get("base_commit") or {}).get("sha") or "")
    except Exception:
        return False, "deletes files and its compare payload could not be parsed; refusing"
    if not merge_base or not base_tip:
        return False, "deletes files and its merge-base is unknown; refusing"
    if merge_base == base_tip:
        return True, "deletes file(s) from a current base (deliberate)"
    # Stale base: only refuse for the deletions that would take out something still on the base.
    still_there = []
    for path in deleted:
        chk = run([gh, "api", f"repos/{repo}/contents/{path}?ref={base}"])
        if chk.returncode == 0:
            still_there.append(path)
    if still_there:
        return False, (f"STALE BASE: its base is {merge_base[:8]} but {base} is at {base_tip[:8]}, and "
                       f"merging would DELETE {', '.join(still_there)} which {base} still has - "
                       f"rebase onto {base}, keep both sides, re-run checks and re-approve")
    return True, "deletes only files that are already gone from the base"


BOARD_DB = Path(os.path.expanduser("~")) / "AppData/Local/hermes/kanban/boards/genelife/kanban.db"
STATE_FILE = Path(__file__).with_name("auto_lander_state.json")
# The seam between "GitHub says merged" and "the board says done". This script cannot mutate the
# board (it runs as a cron child), so it APPENDS one JSON line per merge here; `landed_apply.py`
# drains the file on the board's side. A durable queue instead of the old "Auto-landed: ..." prose
# comment, which the dispatcher's respawn guard then had to be taught to ignore.
LANDED_QUEUE = Path(__file__).with_name("landed-queue.jsonl")
# Statuses that may be landed: `review` is the new workflow, `done` is kept for cards and workers
# that still complete before the merge.
LANDABLE_STATUSES = ("review", "done")
PR_URL_RE = re.compile(r"https://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+/pull/\d+")

# A reviewer approval of a specific head SHA: "REVIEW-APPROVED <sha>", a comment on the card.
# Pinned to the SHA it reviewed (7-40 hex) so approving commit A cannot land commit B.
APPROVAL_RE = re.compile(r"REVIEW-APPROVED\s+([0-9a-fA-F]{7,40})", re.IGNORECASE)

# WHO may author that marker. The gate is the one thing between a worker's claim and develop, so a
# marker accepted from the CLAIMANT is not a gate at all: a worker that approves its own PR has
# simply deleted the review step (t_ccdce799 posted two such markers on its own card, one of them
# opening with the words "Independent review"). An approval therefore needs an author that is
#   (1) IN this explicit allowlist - named, small and reviewable, so widening who may approve is a
#       visible diff instead of an inline string buried in the gate, and
#   (2) NOT the card's own WORKER. An operator/reviewer identity MAY approve a card it is assigned:
#       `docs/plans/BOARD.md` documents the tech-leader reviewing its own cards as the review of last
#       resort ("the tech-leader's own cards are approved by the tech-leader too ... so nothing lands
#       unread"), so disqualifying every author==assignee pair made every tech-leader-assigned card
#       permanently unmergeable. A producer/bot profile is still never a reviewer: no bot may approve
#       the work it produced, own card or not.
REVIEWER_ALLOWLIST: frozenset[str] = frozenset({"tech-leader", "user"})

# Identities that may review a card they are themselves assigned to (see is_reviewer).
OPERATOR_IDENTITIES: frozenset[str] = REVIEWER_ALLOWLIST

# task_id -> [(head SHA, comment author)] for every REVIEW-APPROVED comment on the card. The AUTHOR
# is kept because the gate must reject the card's own worker; recording only the SHA made a
# self-approval indistinguishable from a review. Refilled every tick from task_comments.
APPROVALS: dict[str, list[tuple[str, str]]] = {}

# A run summary that CLAIMS an approval. It is a claim, never a marker: the merge gate above reads
# comments only, so a summary saying "reviewed and approved at head <sha>" (t_cadaca1e) authorises
# nothing and would leave the PR unlandable with no gap visible anywhere on the board. Recognising
# the claim is the whole point of the diagnostic below - it exists to make the missing comment LOUD,
# and it never feeds a merge.
#
# A bare mention of the WORDING is not a claim. A summary that documents the workflow ("the lander
# merge condition, the REVIEW-APPROVED <full head sha> marker") is talking about the gate, and
# firing on it made the alarm cry wolf on two live cards the first time it ran - the fastest way to
# have a diagnostic ignored. So the marker form must be followed by an actual head SHA, and the
# prose form must say the diff was approved AT A HEAD.
SUMMARY_APPROVAL_RE = re.compile(
    r"REVIEW-APPROVED\s+[0-9a-fA-F]{7,40}"      # the marker itself, quoted with a real sha
    r"|\bapproved\s+at\s+head\b",              # "reviewed and approved at head <sha>"
    re.IGNORECASE)

# A card id as the board issues them (t_ + 8 hex). Used to honour a PR that states which card it
# belongs to when the card carries no branch_name (scratch workspaces) - see open_prs_without_a_card.
CARD_ID_RE = re.compile(r"\bt_[0-9a-f]{8}\b")
# The receipt payload is JSON (`{"ok": true}`); accept the Python spelling too in case a
# future writer renders it with repr().
OK_RE = re.compile(r"['\"]ok['\"]\s*:\s*(?:true|True)")
# A bare PR number, in the shape the card bodies ask the worker to report ("PR #29").
PR_NUM_RE = re.compile(r"\bPR\s*:?\s*#(\d{1,5})\b")


def gh_bin() -> str:
    """Resolve a gh that Windows can actually spawn.

    The bundled `gh` in the Hermes bin dir is a POSIX shell wrapper, which CreateProcess cannot
    execute; a real gh.exe sits beside it. Prefer an explicit .exe.
    """
    for cand in (
        shutil.which("gh.exe"),
        str(Path(os.path.expanduser("~")) / "AppData/Local/hermes/bin/gh.exe"),
        shutil.which("gh"),
    ):
        if cand and Path(cand).exists():
            return cand
    return "gh"


def run(cmd: list[str], timeout: int = 120) -> subprocess.CompletedProcess:
    return subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace",
                          timeout=timeout)


def load_state() -> dict:
    try:
        return json.loads(STATE_FILE.read_text(encoding="utf-8"))
    except Exception:
        return {}


def save_state(state: dict) -> None:
    try:
        STATE_FILE.write_text(json.dumps(state, indent=1), encoding="utf-8")
    except Exception:
        pass


def record_landing(card: dict, *, repo: str | None, number: str, head_sha: str,
                   checks: str, approved_by: str = "") -> None:
    """Append one landing to `landed-queue.jsonl`, de-duplicated by (card, PR).

    Append-only and idempotent: a line is only ever written after `gh pr merge` returned 0, and
    `landed_apply.py` removes lines it has applied, so a re-run cannot double-write a closed card.
    This file is the lander's entire output contract with the board.
    """
    entry = {
        "at": int(datetime.datetime.now(datetime.timezone.utc).timestamp()),
        "task_id": card["task_id"],
        "pr_url": card["pr_url"],
        "repo": repo,
        "number": number,
        "head_sha": head_sha,
        "checks": checks,
        "status_at_merge": card.get("status"),
        # WHO authorised the merge. The queue is the durable record of a landing, so the merge's
        # authority must be auditable from it - not inferred later from a comment that may since
        # have been edited or deleted.
        "approved_by": approved_by,
    }
    try:
        existing = LANDED_QUEUE.read_text(encoding="utf-8").splitlines() if LANDED_QUEUE.exists() else []
        for line in existing:
            line = line.strip()
            if not line:
                continue
            try:
                if json.loads(line).get("pr_url") == entry["pr_url"]:
                    return  # already queued by an earlier tick
            except json.JSONDecodeError:
                continue
        with LANDED_QUEUE.open("a", encoding="utf-8") as fh:
            fh.write(json.dumps(entry, sort_keys=True) + "\n")
    except OSError:
        pass  # the merge stands; the card can still be closed by hand from the summary line


def landed_pairs(state: dict) -> set[tuple[str | None, str]]:
    """'(repo, number)' for every PR already recorded landed, keyed by identity, not URL string.

    Identity matters because the same landed PR can be represented by two different URLs (a bare
    number resolved against the wrong repo), and the URL-string guard then never matches. Filtering
    on the value 'merged' also skips the 'unclaimed:' and note-valued entries.
    """
    out: set[tuple[str | None, str]] = set()
    for url, val in state.items():
        if val == "merged":
            out.add((repo_of(url), str(url).rsplit("/", 1)[-1]))
    return out


def open_develop_prs(gh: str) -> dict[str, list[dict]]:
    """Every OPEN, develop-targeting PR per repo - one `gh pr list` per repo, shared by the whole tick.

    Three consumers need this list: the card->PR link (PR body names its card, PR head branch named
    in the card), the bare-number repo disambiguation in `_resolve_number`, and the unclaimed report.
    Fetching it separately per consumer is how the lander managed to disagree with itself between
    the merge loop and the "PRs with no card behind them" pass.
    """
    out: dict[str, list[dict]] = {}
    for repo in sorted(REQUIRED_CHECKS):
        res = run([gh, "pr", "list", "--repo", repo, "--state", "open", "--base", "develop",
                   "--json", "number,url,body,headRefName,title,createdAt", "--limit", "50"], timeout=120)
        if res.returncode != 0:
            continue
        try:
            rows = json.loads(res.stdout)
        except Exception:
            continue
        out[repo] = rows
        # Remember every PR's OWN title, so a problem line can name the PR instead of borrowing the
        # card's title. A card title printed in a PR's place is indistinguishable from a fact, and it
        # reported a merged minimap PR as "household becomes an opening side tab".
        for row in rows:
            if row.get("url") and row.get("title"):
                PR_TITLES[str(row["url"])] = str(row["title"])
    return out


def number_index(open_prs: dict[str, list[dict]]) -> dict[str, list[str]]:
    """'28' -> ['takethispie/GeneLife.Desktop'] for repos currently holding an OPEN PR number 28."""
    idx: dict[str, list[str]] = {}
    for repo, rows in open_prs.items():
        for row in rows:
            idx.setdefault(str(row.get("number")), []).append(repo)
    return idx


def card_texts() -> dict[str, dict]:
    """task_id -> {title, assignee, status, text, ws, branch, repo} for every landable card.

    `text` is the card body + its comments + its COMPLETED event summaries. Events are included
    because the completion summary is often the ONLY record that names the PR ("I read the PR #29
    diff cold"): client PRs #29 and #28 had no comment and no body carrying the URL, so this lander
    saw them as card-free, reported each once, and then never looked at them again.

    The lander's own "Auto-landed: merged PR #N" comments are EXCLUDED: they carry a bare number that
    belongs to whichever repo that card sat on, and reading them back is exactly the #19/#23
    mis-targeting bug. Comments are read in id order, so a later mention wins over an early aside.

    `status` travels with each card because the merge gate depends on it: a `review` card is what
    the new workflow expects, a `done` card is a legacy completion that still has an open PR.
    """
    out: dict[str, dict] = {}
    if not BOARD_DB.exists():
        return out
    con = sqlite3.connect(f"file:{BOARD_DB}?mode=ro", uri=True)
    try:
        for tid, title, assignee, ws, branch, status, body in con.execute(
                "SELECT id, title, assignee, workspace_path, branch_name, status, body FROM tasks "
                f"WHERE status IN ({','.join('?' * len(LANDABLE_STATUSES))})", LANDABLE_STATUSES):
            out[tid] = {"title": title or "", "assignee": assignee, "status": status,
                        "text": body or "", "ws": ws, "branch": branch}
        for tid, body in con.execute(
                "SELECT c.task_id, c.body FROM task_comments c "
                "JOIN tasks t ON t.id = c.task_id "
                f"WHERE t.status IN ({','.join('?' * len(LANDABLE_STATUSES))}) "
                "ORDER BY c.id", LANDABLE_STATUSES):
            if tid not in out:
                continue
            text = str(body or "")
            if "Auto-landed:" in text:
                continue
            out[tid]["text"] += "\n" + text
        for tid, payload in con.execute(
                "SELECT e.task_id, e.payload FROM task_events e "
                "JOIN tasks t ON t.id = e.task_id "
                f"WHERE t.status IN ({','.join('?' * len(LANDABLE_STATUSES))}) "
                "AND e.kind = 'completed' ORDER BY e.id", LANDABLE_STATUSES):
            if tid not in out:
                continue
            out[tid]["text"] += "\n" + (payload if isinstance(payload, str) else json.dumps(payload))
    finally:
        con.close()
    for info in out.values():
        info["repo"] = repo_of_card(info["ws"], info["branch"], info["text"])
    return out


def _resolve_number(num: str, repo_hint: str, idx: dict[str, list[str]]) -> str:
    """Which repo a bare 'PR #N' mentioned on a card belongs to.

    A number is unique only WITHIN a repo, so the heuristic default is a guess. Prefer a repo that
    currently has an OPEN develop PR numbered N: that is real evidence, and taking the default
    instead made the client's PR #28 resolve to the SIMULATION's #28 (a 2023 PR, long merged), which
    the lander recorded as "merged" - so the real PR #28 could never land and nothing said so.
    """
    repos = idx.get(str(num), [])
    if not repos:
        repos = KNOWN_REPOS.get(str(num), [])  # already merged/seen: still the strongest evidence
    if len(repos) == 1:
        return repos[0]
    if repos and repo_hint in repos:
        return repo_hint
    if repos:
        return repos[0]
    return repo_hint


def _head_sha_in(text: str) -> str | None:
    m = re.search(r"head\s*`?([0-9a-f]{7,40})", text)
    return m.group(1) if m else None


def candidates(open_prs: dict[str, list[dict]] | None = None) -> list[dict]:
    """Landable cards (in `review`, or legacy `done`) with the PR that owns them.

    Sources, most authoritative first. A STRUCTURED link is the mechanism; the rest are defences:

    1. the latest `pr_acceptance` receipt (a card completed WITH a completion contract);
    2. **the PR's head branch IS the card's `branch_name` column** - an exact match on the only
       structured link the schema has. This is the mechanism; everything below is a defence;
    3. the PR's OWN title naming the card id (the `(<t_id>) <card title>` convention `card-pr.py`
       writes): a stated claim on a PR whose card has no branch row (older cards);
    4. the PR's OWN body naming the card id - "Residue of t_8b48cbdb (card t_bd10edcd)";
    5. the PR's head branch named in the card's text (legacy prose, e.g. "Implemented on branch
       `fix/...` -> PR #28");
    6. LAST, weakest: the card's free text - a full PR URL, else a bare "PR #N" (the OLD normal
       shape: a full URL in a comment trips the dispatcher's active_pr guard and parks the card),
       resolved against the card's own repo, never a fixed one.

    A prose mention NEVER adopts a PR that a structured link (1-4) already owns, and a card whose
    `branch_name` is set but whose prose names a PR on a DIFFERENT branch is recorded in MISMATCHES
    and reported, not adopted. Prose first is what let a card that merely DISCUSSED a PR adopt it -
    t_862bb875 took t_846d742a's Desktop #35.
    """
    if not BOARD_DB.exists():
        return []
    if open_prs is None:
        open_prs = open_develop_prs(gh_bin())
    idx = number_index(open_prs)
    texts = card_texts()
    latest: dict[str, dict] = {}
    MISMATCHES.clear()
    CONFLICTS.clear()
    STALE_BRANCH_CLAIMS.clear()

    # --- 1. receipt source ----------------------------------------------------------------
    con = sqlite3.connect(f"file:{BOARD_DB}?mode=ro", uri=True)
    try:
        rows = con.execute(
            """
            SELECT e.task_id, e.payload, t.title, t.assignee, t.status
            FROM task_events e
            JOIN tasks t ON t.id = e.task_id
            WHERE e.kind = 'pr_acceptance'
              AND t.status IN (%s)
            ORDER BY e.id
            """ % ",".join("?" * len(LANDABLE_STATUSES)), LANDABLE_STATUSES
        ).fetchall()
    finally:
        con.close()
    for task_id, payload, title, assignee, status in rows:
        text = payload if isinstance(payload, str) else json.dumps(payload)
        m = PR_URL_RE.search(text)
        if not m:
            continue
        head = re.search(r"head_sha['\"]?\s*:\s*['\"]([0-9a-f]{40})['\"]", text)
        cls = re.search(r"classification['\"]?\s*:\s*['\"]([a-z_]+)['\"]", text)
        latest[task_id] = {  # later rows win: the newest receipt
            "task_id": task_id,
            "pr_url": m.group(0),
            "head_sha": head.group(1) if head else None,
            "ok": bool(OK_RE.search(text)),
            "classification": cls.group(1) if cls else None,
            "source": "receipt",
            "title": (title or "")[:70],
            "assignee": assignee,
            "status": status,
        }


    # --- 2. THE MECHANISM: the card's `branch_name` IS the PR's head branch -----------------
    # Exact, same repo, same string. No parsing, no guessing: `card_pr.py` wrote that column when
    # it opened the PR, and the dispatcher wrote it when it created a worktree. This is the link.
    #
    # The guards that caught real bugs are DEFENCES on top of it, and they only ever VETO a match:
    #   * a PR whose title names ANOTHER card is not this card's PR (CONFLICTS, reported not adopted);
    #   * a card may only own a PR in ITS OWN repo (numbers are per-repo: both repos having a PR #84
    #     is normal, and pairing a Desktop PR with a sim card was reported as "card t_67c37fcb").
    def _claim(tid: str, info: dict, url: str, source: str) -> None:
        latest[tid] = {
            "task_id": tid, "pr_url": url, "head_sha": None, "ok": False,
            "classification": None, "source": source,
            "title": (info["title"] or "")[:70], "assignee": info["assignee"],
            "status": info.get("status"),
        }

    pending = [(tid, info) for tid, info in texts.items() if tid not in latest]
    for repo, prs in open_prs.items():
        for row in prs:
            url = row.get("url") or f"https://github.com/{repo}/pull/{row.get('number')}"
            head_ref = str(row.get("headRefName") or "")
            if not head_ref:
                continue
            title_ids = set(CARD_ID_RE.findall(str(row.get("title") or "")))
            for tid, info in pending:
                card_branch = str(info.get("branch") or "").strip()
                if not card_branch or head_ref != card_branch:
                    continue
                if tid in latest:
                    continue
                _pr_repo = repo_of(url)
                if _pr_repo and str(info.get("repo") or "") and info["repo"] != _pr_repo:
                    continue
                if title_ids and tid not in title_ids:
                    CONFLICTS.append((tid, (info["title"] or "")[:70], url, sorted(title_ids)))
                    continue  # the PR states a different owner: the branch match loses
                _claim(tid, info, url, "branch")

    # --- 2b. DEFENCES for cards with no usable branch column (older cards, scratch work) ------
    # A stated link is still a stated link even when it is not the branch column: the title
    # convention `(<t_id>) ...` and a body that names the card. Both are DEMOTED below the
    # structured match above, and a body mention may only speak for a PR whose title names no card
    # at all - a body saying "follows on from t_xxxxxxxx" is a REFERENCE, not ownership.
    for repo, prs in open_prs.items():
        for row in prs:
            url = row.get("url") or f"https://github.com/{repo}/pull/{row.get('number')}"
            body = str(row.get("body") or "")
            head_ref = str(row.get("headRefName") or "")
            title_ids = set(CARD_ID_RE.findall(str(row.get("title") or "")))
            # A PR belongs to AT MOST ONE card. 2a already settled the structured matches; a defence
            # below may not hand the same PR to a second card on weaker evidence.
            owner = next((t for t, c in latest.items() if c["pr_url"] == url), None)
            for tid, info in pending:
                if tid in latest:
                    continue
                if owner is not None and owner != tid:
                    continue
                card_branch = str(info.get("branch") or "").strip()
                named = bool(re.search(rf"(?<![0-9A-Za-z]){re.escape(tid)}(?![0-9A-Za-z])", body))
                _pr_repo = repo_of(url)
                if _pr_repo and str(info.get("repo") or "") and info["repo"] != _pr_repo:
                    continue
                if tid in title_ids:
                    # The PR title NAMES this card: a stated claim, and it must not be vetoed by a
                    # branch_name that matches no open PR head. That column is stamped from the
                    # (truncated) card title when a scratch card is dispatched, so a worker that
                    # pushes its own branch leaves it stale - it is EVIDENCE, not a veto (Desktop
                    # #88 / t_64c290e0 sat green and approved forever because of `if card_branch:
                    # continue`). The disagreement is reported so the stale column is visible.
                    if card_branch and head_ref != card_branch:
                        STALE_BRANCH_CLAIMS.append(
                            (tid, (info["title"] or "")[:70], url, head_ref, card_branch))
                    _claim(tid, info, url, "pr-title")
                elif not card_branch and named and not title_ids:
                    # A body mention is a REFERENCE unless the card has no branch claim of its own.
                    _claim(tid, info, url, "pr-body")

    # Every PR a STATED link (receipt, branch column, title, body) already owns - a passing prose
    # mention, of the PR or of its branch, may not take one of these.
    explicit_owned = {(repo_of(c["pr_url"]), str(c["pr_url"]).rsplit("/", 1)[-1])
                      for c in latest.values()}
    by_url = {row.get("url") or f"https://github.com/{repo}/pull/{row.get('number')}": row
              for repo, prs in open_prs.items() for row in prs}

    # 2c. legacy medium: the PR's head branch is NAMED in the card's own text - still prose-level,
    # so it cannot steal a PR a stated link owns, and a card carrying its own branch_name ignores a
    # PR whose head is a DIFFERENT branch (that is the mismatch case, not this card's PR). Without
    # this guard, a card that merely mentions a conflicting branch in a coordination note
    # (t_4e2a9840 names another card's 'perf/godot-dev/overview-tier') would adopt THAT branch's PR.
    for repo, prs in open_prs.items():
        for row in prs:
            url = row.get("url") or f"https://github.com/{repo}/pull/{row.get('number')}"
            head_ref = str(row.get("headRefName") or "")
            if not head_ref:
                continue
            if (repo_of(url), str(url).rsplit("/", 1)[-1]) in explicit_owned:
                continue
            for tid, info in pending:
                if tid in latest:
                    continue
                card_branch = str(info.get("branch") or "")
                _pr_repo = repo_of(url)
                if _pr_repo and str(info.get("repo") or "") and info["repo"] != _pr_repo:
                    continue
                if card_branch and head_ref != card_branch:
                    continue
                if head_ref in info["text"]:
                    _claim(tid, info, url, "branch")


    # --- 3. free text, LAST and weakest ------------------------------------------------------
    # Workers report the PR as a bare "PR #N" (a full URL in a comment trips the dispatcher's
    # active_pr guard and parks the card), so a bare number is a NORMAL shape and stays a valid
    # claim - but only as a LAST RESORT:
    #   * a PR a stated link already owns is NOT stolen by a prose mention on another card;
    #   * a card carrying a branch_name whose prose names a DIFFERENT branch is a MISMATCH - it is
    #     reported once and the PR is never adopted, instead of silently landing another branch's PR.
    for task_id, info in texts.items():
        if task_id in latest:
            continue
        text = info["text"]
        m = PR_URL_RE.search(text)
        if m and repo_of(m.group(0)) in REQUIRED_CHECKS:
            url = m.group(0)
        else:
            nums = PR_NUM_RE.findall(text)
            if not nums:
                continue
            num = nums[-1]  # the LAST mention: a card's final report beats an early aside
            repo = _resolve_number(num, info["repo"], idx)
            if not repo:
                # No repo evidence on the card AND no open/known PR with that number: building a URL
                # against a guessed repo is exactly the mis-targeting this function exists to stop,
                # so there is nothing safe to resolve. Silent, because a wrong repo would be worse.
                continue
            url = f"https://github.com/{repo}/pull/{num}"
        if (repo_of(url), str(url).rsplit("/", 1)[-1]) in explicit_owned:
            continue  # a stated link owns it; a passing mention does not get to adopt it
        card_branch = str(info.get("branch") or "")
        head_ref = str((by_url.get(url) or {}).get("headRefName") or "")
        if repo_of(url) and str(info.get("repo") or "") and info["repo"] != repo_of(url):
            continue  # another repo's PR: numbers are per-repo, never adopt across
        if card_branch and head_ref and head_ref != card_branch:
            MISMATCHES.append((task_id, (info["title"] or "")[:70], url, head_ref, card_branch))
            continue  # the prose names a PR on another branch: report, do not adopt
        _claim(task_id, info, url, "comment")
    return list(latest.values())


def _as_card(tid: str, info: dict, url: str, source: str) -> dict:
    return {"task_id": tid, "pr_url": url, "head_sha": None, "ok": False,
            "classification": None, "source": source,
            "title": (info.get("title") or "")[:70], "assignee": info.get("assignee"),
            "status": info.get("status")}


def link_pr_to_card(url: str, row: dict | None, claimed_ids: set[str],
                    texts: dict[str, dict] | None = None) -> dict | None:
    """The landable card that owns this open PR, or None if it is genuinely card-free.

    The same evidence as candidates(), applied to ONE already-known PR: the branch COLUMN first,
    then the title convention, then a body that names the card on a title-less PR. This is what
    lets a PR that was reported card-free be re-checked on a later tick instead of skipped forever.
    """
    body = str((row or {}).get("body") or "")
    head_ref = str((row or {}).get("headRefName") or "")
    # The PR TITLE owns the association here too (see candidates()): the team convention is
    # `... (t_<card>)` in the title, and that is a stated claim. A body mention is often only a
    # REFERENCE - a PR saying "follows the household-side-tab work (t_xxxxxxxx)" must not be
    # credited to that card. Without this, the re-check path here re-attached a merged minimap PR
    # to an old household card and reported it, under the wrong title, every tick.
    title_ids = set(CARD_ID_RE.findall(str((row or {}).get("title") or "")))
    _pr_repo = repo_of(url)
    cards_by_tid = (texts or card_texts())
    for tid, info in cards_by_tid.items():
        if tid in claimed_ids:
            continue
        if _pr_repo and str(info.get("repo") or "") and info["repo"] != _pr_repo:
            continue  # a card in another repo can never own this PR
        card_branch = str(info.get("branch") or "").strip()
        if card_branch and head_ref == card_branch and (not title_ids or tid in title_ids):
            return _as_card(tid, info, url, "branch")  # the structured link
        if tid in title_ids:
            return _as_card(tid, info, url, "reported")
        if title_ids:
            continue  # the title names its owner; body mentions are references
        if re.search(rf"(?<![0-9A-Za-z]){re.escape(tid)}(?![0-9A-Za-z])", body):
            return _as_card(tid, info, url, "reported")
        if head_ref and head_ref in info["text"]:
            return _as_card(tid, info, url, "reported")
    return None


def is_reviewer(author: str, assignee: str) -> bool:
    """True when `author` may approve the card assigned to `assignee`.

    Two conditions, both required: the author is not the card's own worker (self-approval is the
    hole this closes - a marker written by the claimant authorises nothing, whatever it says), and
    the author is in the explicit REVIEWER_ALLOWLIST. An empty/unknown author is never a reviewer:
    "whoever the board failed to record" must not be the most powerful identity in the gate.
    """
    who = (author or "").strip().lower()
    if not who or who not in REVIEWER_ALLOWLIST:
        return False
    # The claimant is disqualified — unless the claimant is an operator/reviewer identity, whose
    # self-review is the documented last resort (BOARD.md). A worker never is.
    if who == (assignee or "").strip().lower():
        return who in OPERATOR_IDENTITIES
    return True


def load_approvals() -> None:
    """Refill APPROVALS: task_id -> [(head SHA, author)] from REVIEW-APPROVED comments on the card.

    Comments only, ordered by id: an approval is a reviewer-authored statement on the card, not a
    prose guess from a PR. Several approvals may exist (a re-review after a fix); the merge gate
    matches the one that names the CURRENT head, so an approval of an older commit is inert. The
    comment's AUTHOR travels with the SHA because the gate refuses a marker written by the card's
    own assignee (is_reviewer).
    """
    APPROVALS.clear()
    if not BOARD_DB.exists():
        return
    try:
        con = sqlite3.connect(f"file:{BOARD_DB}?mode=ro", uri=True)
        try:
            for tid, author, body in con.execute(
                    "SELECT task_id, author, body FROM task_comments ORDER BY id"):
                for m in APPROVAL_RE.finditer(str(body or "")):
                    APPROVALS.setdefault(str(tid), []).append(
                        (m.group(1).lower(), str(author or "").strip()))
        finally:
            con.close()
    except Exception:
        pass


def latest_run_summaries() -> dict[str, str]:
    """task_id -> its LATEST non-empty run summary (`task_runs.summary`), or {}.

    Read-only, and tolerant of a board whose schema predates `task_runs`: a diagnostic must never be
    the thing that stops the lander from merging.
    """
    out: dict[str, str] = {}
    if not BOARD_DB.exists():
        return out
    try:
        con = sqlite3.connect(f"file:{BOARD_DB}?mode=ro", uri=True)
        try:
            # ordered by id, so the newest run's summary wins; a run with no summary is not news
            for tid, summary in con.execute(
                    "SELECT task_id, summary FROM task_runs "
                    "WHERE summary IS NOT NULL AND summary != '' ORDER BY id"):
                out[str(tid)] = str(summary)
        finally:
            con.close()
    except Exception:
        return {}
    return out


def summary_only_approvals(approvals: dict[str, list[str]]) -> list[tuple[str, str, str]]:
    """DONE cards whose latest run summary CLAIMS an approval that is not on the card.

    Returns (task_id, title, summary) for each. A merge is authorised by a `REVIEW-APPROVED <sha>`
    COMMENT and by nothing else, so when the only record of an approval is the prose a worker wrote
    into its run summary, that approval does not exist: the PR cannot land and the board shows a
    completed card with no reason why. That is exactly the t_cadaca1e shape.

    Deliberately `done` only. A `review` card without the marker already gets a standing problem line
    from the merge gate ("has no tech-leader approval for head ..."), so widening this to `review`
    would only duplicate it; the silent case is a card that has LEFT the review lane.
    """
    out: list[tuple[str, str, str]] = []
    summaries = latest_run_summaries()
    if not summaries or not BOARD_DB.exists():
        return out
    try:
        con = sqlite3.connect(f"file:{BOARD_DB}?mode=ro", uri=True)
        try:
            rows = con.execute("SELECT id, title FROM tasks WHERE status = 'done'").fetchall()
        finally:
            con.close()
    except Exception:
        return out
    for tid, title in rows:
        tid = str(tid)
        if approvals.get(tid):
            continue  # a real marker is on the card: there is no gap to report
        summary = summaries.get(tid) or ""
        if not SUMMARY_APPROVAL_RE.search(summary):
            continue
        out.append((tid, (title or "")[:70], summary))
    return out


def card_branches_all() -> set[str]:
    """Every branch_name any card carries, in ANY status.

    Needed because `card_texts()` only sees landable cards, so a PR whose card is still RUNNING
    looked card-free to the report below. A running card is not a gap - it is work in progress and
    the lander lands it the moment the card is handed to review - so reporting it is a false alarm
    that fires on every in-flight PR. Reads the STATED branch field, not prose, so it cannot be
    spoofed by a card that merely mentions a branch.
    """
    out: set[str] = set()
    if not BOARD_DB.exists():
        return out
    con = sqlite3.connect(f"file:{BOARD_DB}?mode=ro", uri=True)
    try:
        for (branch,) in con.execute(
                "SELECT branch_name FROM tasks WHERE branch_name IS NOT NULL AND branch_name != ''"):
            out.add(str(branch))
    finally:
        con.close()
    return out


def open_prs_without_a_card(open_prs: dict[str, list[dict]], claimed: set[str],
                            claimed_branches: set[str] | frozenset[str] = frozenset()) -> list[str]:
    """Open develop-targeting PRs that NO card claims - the lander's deliberate blind spot.

    The lander merges card-backed PRs only, by design: the completion contract is what makes a merge
    legitimate. A PR opened for a PO-direct request has no card behind it, so it is not merely slow
    or missed this cycle - it is INVISIBLE here permanently, there is no candidate for it. That gap
    stayed silent in both directions (the author assumes automation covers them; the lander reports
    nothing because it never had a candidate) until a fully green Desktop PR sat unmerged.
    This does not merge them - that would dissolve the completion contract - it NAMES them, once, so
    the gap announces itself instead of relying on someone noticing. Once-named is not once-and-
    forgotten: main() re-checks every reported entry on every tick and lands it the moment a `done`
    card claims it.
    """
    out: list[str] = []
    for repo in sorted(open_prs):
        for row in open_prs[repo]:
            url = row.get("url") or f"https://github.com/{repo}/pull/{row.get('number')}"
            # Do NOT test baseRefName here. open_develop_prs() already queries `--base develop`, so the
            # target is guaranteed by the fetch; and the fetch does not request the field, so the test
            # was always `str(None) != "develop"` -> True -> every row skipped, function always []. That
            # silenced the PO-direct-PR report in exactly the case it exists to surface (PR #35, a fully
            # green Desktop PR, sat unnamed). If the field is ever wanted here, add it to the --json list.
            if url in claimed:
                continue
            # A card still RUNNING is not a gap - it is work in progress, and the lander lands the PR
            # the moment the card completes. Treating it as card-free made this report fire on every
            # in-flight PR (PR #44 / card t_1d4599d8, whose title and body both name the card), which
            # is how a useful alarm trains people to ignore it. Match the STATED branch, not prose.
            if str(row.get("headRefName") or "") in claimed_branches:
                continue
            # Second in-flight style: a card dispatched to a scratch workspace has NO branch_name, so
            # the check above cannot see it (that is exactly how PR #44 / card t_1d4599d8 slipped
            # through - its branch field was empty). But the PR itself STATES its card in the body,
            # and open_develop_prs already fetches body, so honour that declaration. Naming a card is
            # not prose inference: it is the author saying which card the work belongs to.
            if CARD_ID_RE.search(str(row.get("body") or "")):
                continue
            out.append(f"{url}  [{str(row.get('title'))[:60]}]  "
                       f"branch '{row.get('headRefName')}': no card claims it")
    return out


def main() -> int:
    dry_run = "--dry-run" in sys.argv
    gh = gh_bin()
    if not Path(gh).exists() and shutil.which(gh) is None:
        print("auto-lander: gh not found; cannot merge anything")
        return 0

    state = load_state()
    KNOWN_REPOS.clear()
    for key in state:  # every PR identity this lander has ever seen (merged, missing, reported)
        url = key[len("unclaimed:"):] if key.startswith("unclaimed:") else key
        if not PR_URL_RE.match(url):
            continue
        repo = repo_of(url)
        bucket = KNOWN_REPOS.setdefault(url.rsplit("/", 1)[-1], [])
        if repo and repo not in bucket:
            bucket.append(repo)
    merged: list[str] = []
    problems: list[str] = []
    would_merge: list[str] = []
    # (repo, number) pairs already recorded landed, taken ONCE up front. A card is never re-read
    # once its PR is landed - and the pair is used, not the URL string, because a bare PR number
    # resolved against the wrong repo produced a DIFFERENT url for the same landed PR, so the
    # string guard below never matched and the card was reported as a problem on every tick.
    landed = landed_pairs(state)

    def problem(card: dict, note: str) -> None:
        """Record one problem line for a card's PR (kept as one site so the merge loop and the
        reported-PR re-check cannot drift in how they report).

        The card's title is NOT the PR's title, and printing one as if it were the other is how a
        stale, wrong association read as fact: the PO was told PR #70 was "household becomes an
        opening side tab" when #70 was the minimap PR and already merged. So name both, always -
        the PR by its own title when the row carries it, the card as `card <id>`.
        """
        pr_title = str(card.get("pr_title") or PR_TITLES.get(str(card.get("pr_url") or ""), "") or "")
        head = f"  {card['pr_url'].rsplit('/', 1)[-1] and 'PR #' + card['pr_url'].rsplit('/', 1)[-1]} "
        head += f'"{pr_title}"' if pr_title else f"{card['pr_url']}"
        problems.append(f"{head}\n    card {card['task_id']} {card['title']}\n    {note}")

    def attempt(card: dict) -> str:
        """Try to land ONE card's PR. Returns 'merged' | 'would' | 'skip'.

        Every safety property lives here, so the merge loop and the reported-PR re-check cannot
        drift apart: neither caller can hand in a card that is not `review`/`done` (both build
        their list from the landable set), and the base/head/checks verification is identical for
        both.
        """
        if card.get("status") not in LANDABLE_STATUSES:
            return "skip"  # running/ready/blocked work is not ours to merge
        if not card["ok"]:
            # A non-ok card is landed only when we know WHY it is non-ok: either the gate structurally
            # cannot read the repo (GATE_BLIND - the private client repo, where the rules API returns
            # 403), or the link came from the card's own text / the PR body / its head branch because
            # no usable receipt existed. In all cases the check verification below decides the merge.
            #
            # This used to allow only 'comment', which silently made the 'pr-body' source dead code:
            # candidates() resolved PRs from PR bodies and this line skipped every one of them.
            gate_blind = (repo_of(card["pr_url"]) in GATE_BLIND
                          and card.get("classification") == "auth")
            if not gate_blind and card.get("source") not in LINK_SOURCES:
                return "skip"  # the gate itself never passed; not our business to land it
        key = card["pr_url"]
        card_pair = (repo_of(card["pr_url"]), str(card["pr_url"]).rsplit("/", 1)[-1])
        if state.get(key) in ("merged", "missing") or card_pair in landed:
            return "skip"  # already landed this run (or a prior one), or known missing: success

        try:
            view = run([gh, "pr", "view", card["pr_url"],
                        "--json", "state,mergeable,mergeStateStatus,headRefOid,baseRefName"])
            if view.returncode != 0:
                err = (view.stderr or view.stdout or "").strip()
                if "Could not resolve to a PullRequest" in err or "Not Found" in err:
                    # The PR does not exist (and never will): a TERMINAL outcome for this card. Record
                    # it as such so it is reported ONCE and never re-tried, instead of re-reporting
                    # every tick - which is what a bare number resolved against the wrong repo did.
                    if state.get(key) != "missing":
                        state[key] = "missing"
                        problem(card, f"{card['pr_url']} (no such PR via gh: {err[:80]})")
                else:
                    # Permission / auth / network / rate-limit: LOUD, and NOT swallowed. A lander
                    # that cannot read a LIVE PR must keep surfacing this rather than passing
                    # silently, so it is deliberately not deduped into the state file.
                    problem(card, f"{card['pr_url']} (unreadable via gh: {err[:80]})")
                return "skip"
            info = json.loads(view.stdout)
        except Exception as exc:  # noqa: BLE001
            note = f"{card['pr_url']} (gh error: {exc})"
            if state.get(key) != note:
                state[key] = note
                problem(card, note)
            return "skip"

        if info.get("state") == "MERGED":
            state[key] = "merged"
            state.pop("unclaimed:" + card["pr_url"], None)
            return "skip"
        if info.get("state") != "OPEN":
            return "skip"

        # ONLY develop. Per the PO (2026-11-27), master is reserved for manual human merges, so no
        # agent or automation may merge into it. A whitelist, not a blacklist: anything whose base is
        # not develop is left alone and reported once.
        if info.get("baseRefName") != "develop":
            note = (f"{card['pr_url']} targets '{info.get('baseRefName')}', not develop - "
                    f"left for the PO (master is human-merge only)")
            if state.get(key) != note:
                state[key] = note
                problem(card, note)
            return "skip"

        head = info.get("headRefOid")
        pinned = str(card["head_sha"] or "")
        if pinned and head:
            # A full SHA (the gate receipt) is compared exactly; a short one (the comment source
            # reports 7 characters) as a prefix. Either way, a commit the verifier never saw stops here.
            same = str(head).startswith(pinned) if len(pinned) < 40 else str(head) == pinned
            if not same:
                note = (f"{card['pr_url']} head moved since it was verified "
                        f"({pinned[:8]} -> {str(head)[:8]}); not merging unseen commits")
                if state.get(key) != note:
                    state[key] = note
                    problem(card, note)
                return "skip"

        if info.get("mergeable") != "MERGEABLE" or info.get("mergeStateStatus") != "CLEAN":
            note = (f"{card['pr_url']} not mergeable yet "
                    f"(mergeable={info.get('mergeable')}, state={info.get('mergeStateStatus')})")
            if state.get(key) != note:
                state[key] = note
                problem(card, note)
            return "skip"

        # ---- MERGE GATE: the diff has been read, by a REVIEWER ------------------------------
        # `review` means "CI green"; it does not mean "right". A write-lock -> read-lock switch
        # passed all four checks and shipped a data race (t_7a31c312), so the merger needs a
        # REVIEW-APPROVED <sha> comment pinned to the head it reviewed.
        #
        # The AUTHOR matters as much as the SHA: on t_ccdce799 the card's own worker posted two
        # markers on its own card (one opening "Independent review") and the lander would have
        # merged on them. A marker written by the assignee - or by anyone outside
        # REVIEWER_ALLOWLIST - is IGNORED, and reported ONCE naming the author: silently ignoring
        # it would be indistinguishable from "no approval yet" and nobody would fix the process.
        # Checked BEFORE the expensive checks call: it is a local read of the board.
        assignee = str(card.get("assignee") or "")
        markers = APPROVALS.get(card["task_id"], [])
        at_head = [(sha, who) for sha, who in markers
                   if (str(head).lower().startswith(sha) if len(sha) < 40
                       else str(head).lower() == sha)]
        approved = [(sha, who) for sha, who in at_head if is_reviewer(who, assignee)]
        if not approved:
            if at_head:
                who = at_head[-1][1] or "(unknown author)"
                if who.strip().lower() == assignee.strip().lower():
                    why = "is the card's own assignee - a worker cannot approve its own work"
                else:
                    why = (f"is not a reviewer (allowed: {', '.join(sorted(REVIEWER_ALLOWLIST))})")
                note = (f"{card['pr_url']} has a 'REVIEW-APPROVED {str(head)[:8]}' marker authored by "
                        f"'{who}', but that author {why}; waiting for a reviewer to approve head "
                        f"{str(head)[:8]} on {card['task_id']}")
            else:
                note = (f"{card['pr_url']} has no tech-leader approval for head {str(head)[:8]} - "
                        f"waiting for a 'REVIEW-APPROVED {str(head)[:8]}' comment on {card['task_id']}")
            if state.get(key) != note:
                state[key] = note
                problem(card, note)
            return "skip"
        approving_author = approved[-1][1]

        # The gate's receipt is NOT enough on a private repo: it only knows the checks the repo declares
        # as required, and GeneLife.Desktop (private, permanently) can declare none, so its receipt can
        # be "ok" with no CI having run. Verify the checks here, at the head SHA the gate receipt pinned.
        ok_checks, check_note = verify_checks(gh, card["pr_url"])
        if not ok_checks:
            note = f"{card['pr_url']} {check_note}"
            if state.get(key) != note:
                state[key] = note
                problem(card, note)
            return "skip"

        # Green checks are not enough: a branch cut before a recent landing DELETES that landing
        # while every check passes (t_8710f338 dropped BuildingFloors.cs this way, 2026-12-03).
        ok_del, del_note = verify_no_stale_deletions(gh, card["pr_url"])
        if not ok_del:
            note = f"{card['pr_url']} {del_note}"
            if state.get(key) != note:
                state[key] = note
                problem(card, note)
            return "skip"

        if dry_run:
            would_merge.append(f"  would merge {card['pr_url']}  [{card['task_id']} {card['title']}]")
            return "would"
        m = run([gh, "pr", "merge", card["pr_url"], "--squash", "--delete-branch"], timeout=180)
        if m.returncode == 0:
            state[key] = "merged"
            landed.add(card_pair)
            state.pop("unclaimed:" + card["pr_url"], None)  # it is no longer an unclaimed PR
            # Record the landing in `landed-queue.jsonl`, NOT on the card. Option 2 (PO, 2026-11-29):
            # the lander does not write to the card.
            #
            # Why not: `hermes kanban comment` refuses from a cron/dispatcher child context with
            # "delegate_task child contexts cannot mutate Kanban tasks via the CLI", and the refusal
            # carries exit code 0 - so every landing since this script existed recorded itself on
            # GitHub and nowhere on the card, silently. Rather than have a read-only cron reach into
            # the board and skip its event log, the landing goes into a durable queue that the
            # board's own side drains (`landed_apply.py`: review -> done, AFTER the merge).
            pr_number = str(card["pr_url"]).rsplit("/", 1)[-1]
            record_landing(card, repo=repo_of(card["pr_url"]), number=pr_number,
                           head_sha=str(head or ""), checks=check_note,
                           approved_by=approving_author)
            merged.append(
                f"  Auto-landed: merged PR #{pr_number} (repo: {repo_of(card['pr_url'])}, squash, "
                f"branch deleted) {card['pr_url']} [{card['task_id']} {card['title']}] after "
                f"verifying {check_note} at {str(head)[:8]}, approved by {approving_author}"
                + ("" if card.get("status") == "review"
                   else "  (card was ALREADY done - reported, not closed by the merge)"))
            return "merged"
        note = f"{card['pr_url']} merge refused: {(m.stderr or m.stdout or '').strip()[:110]}"
        if state.get(key) != note:
            state[key] = note
            problem(card, note)
        return "skip"

    open_prs = open_develop_prs(gh)
    load_approvals()
    cards = candidates(open_prs)
    claimed = {c["pr_url"] for c in cards}

    for card in cards:
        attempt(card)

    # ---- re-evaluate PRs that were ONCE reported as card-free --------------------------------
    #
    # `reported` is a NOTIFICATION, not a verdict. A worker opens its PR and completes the card a
    # minute later, so "no owning done card" is true at report time and false on the next tick.
    # Treating it as terminal is what let four green, reviewed PRs (#160, #29, #28, #25) sit
    # unmerged with nothing surfacing them. Each reported PR is re-checked here, silently:
    #   claimed by a card now -> drop the bookkeeping; the merge loop above owns it;
    #   closed or merged      -> drop it; there is nothing left to land;
    #   no card yet           -> say NOTHING (report-once), and look again next tick;
    #   a `done` card owns it -> land it now, if the full verification passes.
    open_by_url = {row.get("url"): row for rows in open_prs.values() for row in rows}
    texts = None
    for key in [k for k, v in list(state.items())
                if k.startswith("unclaimed:") and v == "reported"]:
        url = key[len("unclaimed:"):]
        if url in claimed:
            state.pop(key, None)
            continue
        row = open_by_url.get(url)
        if row is None:
            # Merged or closed since it was reported: no card behind it, nothing to land, no news.
            if not dry_run:
                state.pop(key, None)
            continue
        if texts is None:
            texts = card_texts()
        card = link_pr_to_card(url, row, {c["task_id"] for c in cards}, texts)
        if card is None:
            continue  # still card-free: silent, exactly-one-report
        state.pop(key, None)
        if dry_run:
            would_merge.append(f"  would merge {url}  [{card['task_id']} {card['title']}]"
                               f"  (was reported card-free)")
            continue
        attempt(card)

    save_state(state)

    # ---- association problems: the two structured statements DISAGREE -------------------------
    # A card whose branch_name matched a PR, but whose PR TITLE names a different card: the branch
    # column says "mine", the PR says "not yours". Neither is chosen; it is reported once and the
    # PR is not adopted. This is the defence that stops the newest misattribution shape (someone
    # reusing a branch, or a title copied from another card) from silently landing the wrong work.
    for tid, title, url, title_ids in CONFLICTS:
        skey = f"conflict:{tid}:{url}"
        note = (f"branch_name of this card IS this PR's head, but the PR title names "
                f"{', '.join(title_ids)} instead - NOT adopted; fix the title or the card's branch")
        if state.get(skey) != note:
            state[skey] = note
            problems.append(f"  {tid} {title}\n    {note}")

    # ---- 'card in review, checks not green' ---------------------------------------------------
    # The review lane is supposed to wait for CI, not for a person. A card sitting in `review`
    # whose PR has failing or missing checks is invisible to a reviewer and to the lander, so it is
    # named once per (card, PR): the checks-blind gap the private repo used to hide.
    for card in cards:
        if card.get("status") != "review" or state.get(card["pr_url"]) in ("merged", "missing"):
            continue
        ok_checks, check_note = verify_checks(gh, card["pr_url"])
        if ok_checks:
            continue
        skey = f"review-not-green:{card['task_id']}:{card['pr_url']}"
        note = f"{card['pr_url']} is waiting in review but {check_note}"
        if state.get(skey) != note:
            state[skey] = note
            problems.append(f"  {card['task_id']} {card['title']}\n    {note}")
    save_state(state)

    # ---- association problems: a prose mention that names the WRONG branch --------------------
    # A done card carrying a branch_name whose prose names a PR on a DIFFERENT branch is reported,
    # never adopted: silently landing another branch's PR is the failure this whole change exists to
    # end. Reported once per (card, PR).
    for tid, title, url, head_ref, card_branch in MISMATCHES:
        skey = f"mismatch:{tid}:{url}"
        note = (f"card names {url}, whose head branch is '{head_ref}', not this card's branch "
                f"'{card_branch}' - prose mention IGNORED (not adopted as this card's deliverable)")
        if state.get(skey) != note:
            state[skey] = note
            problems.append(f"  {tid} {title}\n    {note}")

    # ---- the card's branch_name is stale, but its PR TITLE names it: CLAIMED, and said so -------
    # Not a veto (the claim stands, the PR can land) but not silence either: a synthesised
    # `<type>/<agent>/<slug>` stamp from dispatch is how a green, approved PR went unlanded.
    for tid, title, url, head_ref, card_branch in STALE_BRANCH_CLAIMS:
        skey = f"branch-mismatch:{tid}:{url}"
        note = (f"branch_name '{card_branch}' matches no open PR head, but {url} names this card in "
                f"its TITLE (head '{head_ref}') - CLAIMED via the title; the branch column is stale "
                f"and should be re-stamped")
        if state.get(skey) != note:
            state[skey] = note
            problems.append(f"  {tid} {title}\n    {note}")

    # ---- 'card waiting to land, PR still open, older than N hours' ----------------------------
    # Work the board counts as finished/waiting that develop does not have - the divergence that let
    # Desktop #35 sit unmerged behind a green PR while every lander message still looked clean. A
    # lander that is working says nothing (it merges, or a problem line covers it one tick); this is
    # the standing invariant, reported once per PR regardless of WHY it is stuck. Threshold via
    # AUTO_LANDER_STALE_HOURS (default 6).
    try:
        stale_after = float(os.environ.get("AUTO_LANDER_STALE_HOURS", "6"))
    except ValueError:
        stale_after = 6.0
    stale: list[str] = []
    for card in cards:
        url = card["pr_url"]
        if state.get(url) in ("merged", "missing"):
            continue
        created = str((open_by_url.get(url) or {}).get("createdAt") or "")
        if not created:
            continue
        try:
            born = datetime.datetime.fromisoformat(created.replace("Z", "+00:00"))
        except ValueError:
            continue
        age_h = (datetime.datetime.now(datetime.timezone.utc) - born).total_seconds() / 3600.0
        if age_h < stale_after:
            continue
        skey = "stale:" + url
        if state.get(skey) != "reported":
            state[skey] = "reported"
            stale.append(f"  {card['task_id']} {card['title']}  ({url}, open {age_h:.0f}h)")
    if stale:
        print(f"Auto-lander: {len(stale)} card(s) waiting to land whose PR is still OPEN after "
              f"{stale_after:.0f}h - the board says landed, develop does not have it:")
        print("\n".join(stale))
        save_state(state)

    # ---- an approval that exists ONLY in a run summary ----------------------------------------
    # The merge gate reads `REVIEW-APPROVED <sha>` COMMENTS, so an approval that lives in a run
    # summary is not an approval: nobody can see it on the card, no reviewer can be held to it, and
    # the PR waits forever with a `done` card on top of it. That happened on t_cadaca1e (the summary
    # said "reviewed and approved at head f3b835b" while the card carried no such comment). Reported
    # once per card - the fix is a comment, so silence after the comment appears is correct.
    summary_claims: list[str] = []
    for tid, title, summary in summary_only_approvals(APPROVALS):
        skey = f"summary-approval:{tid}"
        if state.get(skey) == "reported":
            continue
        state[skey] = "reported"
        claim = SUMMARY_APPROVAL_RE.search(summary)
        around = summary[max(0, (claim.start() if claim else 0) - 40):][:110].strip() if claim else ""
        summary_claims.append(
            f"  {tid}  {title}\n    the latest run summary claims an approval ('{around}') but NO "
            f"'REVIEW-APPROVED <sha>' comment exists on the card - a run summary is not a marker, so "
            f"this PR is not landable and the board gives no other reason")
    if summary_claims:
        print(f"Auto-lander: {len(summary_claims)} card(s) CLAIM a review approval that is not on "
              f"the board (write the REVIEW-APPROVED <sha> comment, or the approval does not exist):")
        print("\n".join(summary_claims))
        save_state(state)

    # Name, ONCE, any open develop-targeting PR that NO card claims: exactly one `unlinked PR` line
    # per PR, never attached to a guessed card. The lander merges card-backed PRs only, so a
    # PO-direct PR is invisible here permanently: nothing above will ever report it, in either
    # direction. Deliberately NOT inside the `if merged or problems` guard below - an unclaimed PR
    # is precisely the case where nothing else fires, so gating the message on other work would keep
    # it silent, which is the failure this exists to end.
    unclaimed = []
    for entry in open_prs_without_a_card(open_prs, {c["pr_url"] for c in cards}, card_branches_all()):
        key = "unclaimed:" + entry.split("  [")[0]
        if state.get(key) != "reported":
            state[key] = "reported"
            unclaimed.append(f"  unlinked PR {entry}")
    if unclaimed:
        print(f"Auto-lander: {len(unclaimed)} open PR(s) match NO card. Not merged by design - the "
              f"completion contract is what makes a merge legitimate - so LAND THESE BY HAND:")
        print("\n".join(unclaimed))
        save_state(state)

    if merged or problems or would_merge:
        out = []
        if merged:
            out.append(f"Auto-lander merged {len(merged)} PR(s):")
            out.extend(merged)
        if would_merge:
            out.append(f"Auto-lander DRY RUN — {len(would_merge)} PR(s) would be merged:")
            out.extend(would_merge)
        if problems:
            out.append(f"Auto-lander could not land {len(problems)} card PR(s):")
            out.extend(problems)
        print("\n".join(out))
    return 0


if __name__ == "__main__":
    sys.exit(main())