#!/usr/bin/env python3
"""card_link_selftest.py - the card<->PR link, tested without touching the board or GitHub.

    python card_link_selftest.py

Every case is a bug this board has actually had, or the acceptance criterion that replaced it:

  * a `review` card whose branch IS the PR head is linked by the COLUMN, not by prose;
  * a `done` card with only "PR #84" in prose is still found (the legacy last resort);
  * a card that merely DISCUSSES a PR on another branch is a MISMATCH, never adopted;
  * a PR whose title names a DIFFERENT card beats a branch match as a CONFLICT, never adopted;
  * a PR matching no card is reported as `unlinked PR` exactly once and attached to nothing;
  * `landed_apply` closes a `review` card AFTER the merge, and refuses to touch one that is not
    in review;
  * `stamp_branch` writes once, records an event, and is idempotent.

Runs against a COPY of the live board's schema in a temp dir, so it can never mutate the board.
"""

from __future__ import annotations

import json
import shutil
import sqlite3
import sys
import tempfile
import time
from pathlib import Path

sys.path.insert(0, str(Path(__file__).resolve().parent))

import auto_lander as al  # noqa: E402
import board_link as bl   # noqa: E402
import landed_apply as la  # noqa: E402

FAILURES: list[str] = []


def check(label: str, cond: bool, detail: str = "") -> None:
    print(("  ok   " if cond else "  FAIL ") + label + (f"  [{detail}]" if detail and not cond else ""))
    if not cond:
        FAILURES.append(label)


def fresh_board() -> Path:
    tmp = Path(tempfile.mkdtemp(prefix="cardlink-"))
    db = tmp / "kanban.db"
    shutil.copy(bl.DEFAULT_BOARD_DB, db)
    con = sqlite3.connect(db)
    con.execute("DELETE FROM tasks")
    con.execute("DELETE FROM task_comments")
    con.execute("DELETE FROM task_events")
    con.commit()
    con.close()
    return db


def add_card(db: Path, tid: str, *, title: str, status: str, branch: str | None = None,
             body: str = "", assignee: str = "tech-leader",
             workspace: str = "G:/dev/GeneLife.Desktop") -> None:
    con = sqlite3.connect(db)
    con.execute(
        "INSERT INTO tasks (id, title, body, assignee, status, priority, created_by, created_at, "
        "workspace_kind, workspace_path, branch_name, consecutive_failures, goal_mode, block_recurrences) "
        "VALUES (?,?,?,?,?,0,'test',?,'scratch',?,?,0,0,0)",
        (tid, title, body, assignee, status, int(time.time()), workspace, branch))
    con.commit()
    con.close()


def add_comment(db: Path, tid: str, body: str) -> None:
    con = sqlite3.connect(db)
    con.execute("INSERT INTO task_comments (task_id, author, body, created_at) VALUES (?,?,?,?)",
                (tid, "test", body, int(time.time())))
    con.commit()
    con.close()


def pr(number: int, branch: str, title: str = "", body: str = "",
       repo: str = "takethispie/GeneLife.Desktop") -> dict:
    return {"number": number, "url": f"https://github.com/{repo}/pull/{number}", "title": title,
            "body": body, "headRefName": branch, "createdAt": "2026-12-02T00:00:00Z"}


def main() -> int:
    db = fresh_board()
    al.BOARD_DB = db

    add_card(db, "t_00000001", title="review card with a branch", status="review",
             branch="fix/main-dev/alpha")
    add_card(db, "t_00000002", title="legacy done card, prose only", status="done")
    add_comment(db, "t_00000002", "Opened PR #84 for this. Done.")
    add_card(db, "t_00000003", title="card that discusses another branch", status="review",
             branch="fix/main-dev/beta")
    add_comment(db, "t_00000003", "see also the PR on fix/main-dev/other (PR #84)")
    add_card(db, "t_00000004", title="branch clashes with a titled PR", status="review",
             branch="fix/main-dev/gamma")
    add_card(db, "t_00000005", title="no branch, no PR", status="review")

    open_prs = {"takethispie/GeneLife.Desktop": [
        pr(90, "fix/main-dev/alpha", title="(t_00000001) review card with a branch"),
        pr(84, "fix/main-dev/other", title="legacy prose PR"),
        pr(91, "fix/main-dev/gamma", title="(t_00000005) a different card entirely"),
        pr(92, "fix/main-dev/orphan", title="orphan work"),
    ], "takethispie/GeneLife": []}

    cards = {c["task_id"]: c for c in al.candidates(open_prs)}
    print("association")
    check("review card linked by the branch COLUMN",
          cards.get("t_00000001", {}).get("source") == "branch", str(cards.get("t_00000001")))
    check("legacy done card still found from prose (last resort)",
          cards.get("t_00000002", {}).get("source") in ("comment", "branch"),
          str(cards.get("t_00000002")))
    check("a card discussing another branch does NOT adopt that PR",
          cards.get("t_00000003", {}).get("pr_url") is None
          or "beta" in cards["t_00000003"]["pr_url"],
          str(cards.get("t_00000003")))
    check("the discussing card reports a MISMATCH instead",
          any(m[0] == "t_00000003" for m in al.MISMATCHES), str(al.MISMATCHES))
    check("branch match vetoed by a title naming another card",
          "t_00000004" not in cards, str(cards.get("t_00000004")))
    check("...and reported as a CONFLICT",
          any(c[0] == "t_00000004" for c in al.CONFLICTS), str(al.CONFLICTS))

    # unlinked: the orphan PR, named once, attached to no card
    claimed = {c["pr_url"] for c in cards.values()}
    unlinked = al.open_prs_without_a_card(open_prs, claimed, al.card_branches_all())
    check("orphan PR reported as one `unlinked PR` line",
          len(unlinked) == 1 and "pull/92" in unlinked[0], str(unlinked))
    check("no card was attached to the orphan",
          all("pull/92" not in (c.get("pr_url") or "") for c in cards.values()))

    print("branch stamping")
    check("stamp writes the column", bl.stamp_branch("t_00000005", "fix/main-dev/delta", path=db) is True)
    check("stamp is idempotent", bl.stamp_branch("t_00000005", "fix/main-dev/delta", path=db) is False)
    check("branch_name is readable", bl.read_card("t_00000005", path=db)["branch_name"] == "fix/main-dev/delta")
    con = sqlite3.connect(db)
    kinds = [r[0] for r in con.execute("SELECT kind FROM task_events WHERE task_id='t_00000005'")]
    con.close()
    check("stamp records a branch_recorded event", kinds.count("branch_recorded") == 1, str(kinds))

    print("landed queue -> done after merge")
    queue = Path(tempfile.mkdtemp(prefix="landedq-")) / "landed-queue.jsonl"
    journal = queue.parent / "landed-journal.jsonl"
    queue.write_text(json.dumps({"task_id": "t_00000001",
                                 "pr_url": "https://github.com/takethispie/GeneLife.Desktop/pull/90",
                                 "repo": "takethispie/GeneLife.Desktop", "number": "90",
                                 "head_sha": "a" * 40, "checks": "build+runtime green",
                                 "status_at_merge": "review"}) + "\n"
                     + json.dumps({"task_id": "t_00000002",
                                   "pr_url": "https://github.com/takethispie/GeneLife.Desktop/pull/84",
                                   "repo": "takethispie/GeneLife.Desktop", "number": "84",
                                   "head_sha": "b" * 40, "checks": "green",
                                   "status_at_merge": "done"}) + "\n", encoding="utf-8")

    calls: list[tuple] = []

    def fake_kanban(*args, timeout: int = 120):
        calls.append(args)
        if args and args[0] == "complete":
            con = sqlite3.connect(db)
            con.execute("UPDATE tasks SET status='done' WHERE id=?", (args[1],))
            con.commit()
            con.close()
        return type("R", (), {"returncode": 0, "stdout": "", "stderr": ""})()

    real_board_db, real_kanban = bl.board_db, bl.kanban
    bl.board_db = lambda: db
    bl.kanban = fake_kanban
    try:
        la.main(["--queue", str(queue), "--journal", str(journal)])
    finally:
        bl.kanban = real_kanban
        bl.board_db = real_board_db

    con = sqlite3.connect(db)
    status = dict(con.execute("SELECT id, status FROM tasks"))
    con.close()
    check("review card is done AFTER the merge", status["t_00000001"] == "done")
    check("a card that was already done is not re-completed",
          status["t_00000002"] == "done")
    check("only the review card was completed", len([c for c in calls if c[0] == "complete"]) == 1,
          str(calls))
    check("queue drained", not queue.read_text(encoding="utf-8").strip())
    check("journal records the applied landing",
          '"t_00000001"' in journal.read_text(encoding="utf-8"))

    print()
    if FAILURES:
        print(f"FAILED ({len(FAILURES)}): " + "; ".join(FAILURES))
        return 1
    print("card_link_selftest: all checks passed")
    return 0


if __name__ == "__main__":
    sys.exit(main())
