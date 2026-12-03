#!/usr/bin/env python3
"""board_link.py - the one place a card <-> branch <-> PR link is read or written.

Why this module exists
----------------------
Every misattribution on this board (a card title printed as a PR title, a card that
merely DISCUSSED a PR adopting it, the two-repos-both-have-PR-#84 collision) traces to
one cause: the card <-> PR link was inferred from free text. `tasks.branch_name` is the
only structured link the schema has, and the lander already exact-matches on it
(source="branch", its strongest source). It was empty on 91% of cards because nothing
filled it in: the dispatcher only creates a worktree branch for `worktree` cards (199 of
223 cards here are `scratch`, with no branch at all - the worker picks one).

So the link is created where it becomes TRUE: when the PR is opened. `card_pr.py` stamps
`branch_name` from the branch it actually pushes, before the card can reach `review`.
From that moment the association is a column, not a regex.

Nothing here mutates anything except `stamp_branch`, which writes one column plus an
audit event, in one IMMEDIATE transaction.
"""

from __future__ import annotations

import json
import os
import re
import shutil
import sqlite3
import subprocess
import sys
import time
from pathlib import Path

# --------------------------------------------------------------------------------------
# Board
# --------------------------------------------------------------------------------------

DEFAULT_BOARD_DB = (Path(os.path.expanduser("~"))
                    / "AppData/Local/hermes/kanban/boards/genelife/kanban.db")


def board_db() -> Path:
    """The board DB. `HERMES_KANBAN_BOARD_DB` overrides it, so tests never touch the live board."""
    return Path(os.environ.get("HERMES_KANBAN_BOARD_DB") or DEFAULT_BOARD_DB)


def connect_readonly(path: Path | None = None) -> sqlite3.Connection:
    db = Path(path or board_db())
    con = sqlite3.connect(f"file:{db}?mode=ro", uri=True, timeout=30)
    con.row_factory = sqlite3.Row
    return con


def read_card(task_id: str, path: Path | None = None) -> dict | None:
    """The card, or None. Only the columns a card<->PR link needs."""
    if not board_db().exists() and path is None:
        return None
    try:
        with connect_readonly(path) as con:
            row = con.execute(
                "SELECT id, title, body, assignee, status, branch_name, workspace_kind, "
                "workspace_path, project_id, completion_contract, created_at "
                "FROM tasks WHERE id = ?", (task_id,)).fetchone()
    except sqlite3.Error:
        return None
    return dict(row) if row else None


def cards(statuses: tuple[str, ...] | None = None, path: Path | None = None) -> list[dict]:
    """Every card (optionally filtered by status), for the audit paths."""
    q = ("SELECT id, title, body, assignee, status, branch_name, workspace_kind, "
         "workspace_path, project_id, created_at FROM tasks")
    params: tuple = ()
    if statuses:
        q += " WHERE status IN (%s)" % ",".join("?" * len(statuses))
        params = tuple(statuses)
    q += " ORDER BY created_at"
    try:
        with connect_readonly(path) as con:
            return [dict(r) for r in con.execute(q, params)]
    except sqlite3.Error:
        return []


def stamp_branch(task_id: str, branch: str, *, source: str = "card-pr",
                 path: Path | None = None) -> bool:
    """Record the card's branch. Returns True when the row changed.

    Idempotent: a re-run of `card_pr.py` on the same branch writes nothing. The event row
    (`branch_recorded`) is what makes the link auditable on the card itself rather than in
    a script's memory.
    """
    branch = (branch or "").strip()
    if not branch:
        return False
    db = Path(path or board_db())
    con = sqlite3.connect(db, timeout=30, isolation_level=None)
    try:
        con.execute("BEGIN IMMEDIATE")
        row = con.execute("SELECT branch_name FROM tasks WHERE id = ?", (task_id,)).fetchone()
        if row is None:
            con.execute("ROLLBACK")
            return False
        current = str(row[0] or "").strip()
        if current == branch:
            con.execute("ROLLBACK")
            return False
        con.execute("UPDATE tasks SET branch_name = ? WHERE id = ?", (branch, task_id))
        con.execute(
            "INSERT INTO task_events (task_id, run_id, kind, payload, created_at) "
            "VALUES (?, NULL, ?, ?, ?)",
            (task_id, "branch_recorded",
             json.dumps({"branch_name": branch, "previous": current or None, "source": source}),
             int(time.time())))
        con.execute("COMMIT")
        return True
    except sqlite3.Error:
        try:
            con.execute("ROLLBACK")
        except sqlite3.Error:
            pass
        raise
    finally:
        con.close()


# --------------------------------------------------------------------------------------
# Repos and their required checks
# --------------------------------------------------------------------------------------
# GeneLife is PUBLIC and declares TWO required checks through its ruleset (unit, admin-e2e).
# Integration suites are advisory since the PO ruling of 2026-12-03: runnable locally, never a
# merge gate, so a PR may land while they are red. GeneLife.Desktop
# is PRIVATE AND STAYS PRIVATE (PO, 2026-11-28): on this GitHub plan a private repo can
# declare neither branch protection nor rulesets, so verification must happen HERE instead of
# trusting a gate receipt that can only ever say "no checks required".
REQUIRED_CHECKS: dict[str, list[str]] = {
    "takethispie/GeneLife": ["unit", "admin-e2e"],
    "takethispie/GeneLife.Desktop": ["build", "runtime"],
}

BASE_BRANCH = "develop"  # master is human-merge only (PO, 2026-11-27)

PR_URL_RE = re.compile(r"https://github\.com/([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)/pull/(\d+)")
CARD_ID_RE = re.compile(r"\bt_[0-9a-f]{8}\b")
# Branches the dispatcher hands out for worktree cards; they are workspace placeholders, not
# branches anyone pushed, so they are never a card's PR head.
PLACEHOLDER_BRANCH_RE = re.compile(r"^wt/t_[0-9a-f]{8}$")


def repo_of(pr_url: str | None) -> str | None:
    m = PR_URL_RE.match(str(pr_url or ""))
    return m.group(1) if m else None


def pr_number(pr_url: str) -> str:
    return str(pr_url).rstrip("/").rsplit("/", 1)[-1]


def repo_for_path(path: str | None) -> str | None:
    """The board repo a workspace path belongs to ('GeneLife.Desktop' before 'GeneLife')."""
    hay = str(path or "")
    for repo in sorted(REQUIRED_CHECKS, key=len, reverse=True):
        if repo.split("/", 1)[1] in hay:
            return repo
    return None


def all_branches() -> set[str]:
    """Every real branch a card carries, in any status - read from the column, never prose."""
    return {str(c["branch_name"]).strip() for c in cards()
            if (c.get("branch_name") or "").strip()
            and not PLACEHOLDER_BRANCH_RE.match(str(c["branch_name"]).strip())}


# --------------------------------------------------------------------------------------
# gh
# --------------------------------------------------------------------------------------

def gh_bin() -> str:
    """A gh that Windows can actually spawn (the bundled shell wrapper cannot be)."""
    for cand in (shutil.which("gh.exe"),
                 str(Path(os.path.expanduser("~")) / "AppData/Local/hermes/bin/gh.exe"),
                 shutil.which("gh")):
        if cand and Path(cand).exists():
            return cand
    return "gh"


def run(cmd: list[str], timeout: int = 120, cwd: str | None = None) -> subprocess.CompletedProcess:
    return subprocess.run(cmd, capture_output=True, text=True, encoding="utf-8", errors="replace",
                          timeout=timeout, cwd=cwd)


def gh_json(gh: str, args: list[str]) -> tuple[bool, object]:
    res = run([gh, *args])
    if res.returncode != 0:
        return False, (res.stderr or res.stdout or "").strip()
    try:
        return True, json.loads(res.stdout)
    except Exception:
        return False, "could not parse gh output"


def open_prs(gh: str | None = None, base: str = BASE_BRANCH) -> dict[str, list[dict]]:
    """Every OPEN, develop-targeting PR per repo, in one pass per repo.

    One shared read so the audit, the lander and the PR helper cannot disagree with each
    other about what is open.
    """
    gh = gh or gh_bin()
    out: dict[str, list[dict]] = {}
    for repo in sorted(REQUIRED_CHECKS):
        ok, data = gh_json(gh, ["pr", "list", "--repo", repo, "--state", "open",
                                "--base", base, "--limit", "100", "--json",
                                "number,url,title,body,headRefName,baseRefName,createdAt,isDraft"])
        if ok and isinstance(data, list):
            out[repo] = data
    return out


def checks_state(gh: str, pr_url: str, repo: str | None = None) -> tuple[bool, str]:
    """Are the repo's required checks green on this PR? Fails CLOSED for an unknown repo."""
    repo = repo or repo_of(pr_url)
    required = REQUIRED_CHECKS.get(repo or "")
    if not required:
        return False, f"no required-check policy for '{repo}'"
    ok, data = gh_json(gh, ["pr", "checks", pr_url, "--json", "name,state"])
    if not ok:
        return False, f"could not read checks ({str(data)[:80]})"
    seen: dict[str, list[str]] = {}
    for row in data if isinstance(data, list) else []:
        seen.setdefault(str(row.get("name", "")), []).append(str(row.get("state", "")).upper())
    bad = []
    for name in required:
        states = seen.get(name)
        if not states:
            bad.append(f"{name}=missing")
        elif any(s != "SUCCESS" for s in states):  # skip/neutral is not proof
            bad.append(f"{name}={'/'.join(sorted(set(states)))}")
    if bad:
        return False, "required checks not green: " + ", ".join(bad)
    return True, "required checks green: " + ", ".join(required)


# --------------------------------------------------------------------------------------
# Card state transitions (delegated to the tool that OWNS the board)
# --------------------------------------------------------------------------------------

def hermes_bin() -> str:
    for cand in (shutil.which("hermes.exe"), shutil.which("hermes"),
                 str(Path(os.path.expanduser("~")) / "AppData/Local/hermes/bin/hermes.exe"),
                 str(Path(os.path.expanduser("~")) / "AppData/Local/hermes/bin/hermes")):
        if cand and Path(cand).exists():
            return cand
    return "hermes"


def kanban(*args: str, timeout: int = 120) -> subprocess.CompletedProcess:
    return run([hermes_bin(), "kanban", *args], timeout=timeout)


def die(msg: str, code: int = 1) -> int:
    print(f"error: {msg}", file=sys.stderr)
    return code
