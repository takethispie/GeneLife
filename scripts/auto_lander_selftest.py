#!/usr/bin/env python3
"""Controls for auto_lander.py. No network, no repo, no real card is touched.

Run:  python auto_lander_selftest.py        (exit 0 = every control passed)

Why this file exists: the lander has twice shipped a fix that was correct in the new code path and
dead in the old one (a source resolved but skipped, a state value treated as terminal). Each of those
was a one-line bug with a silent failure mode, so the controls below assert BEHAVIOUR - merges that
happen, merges that must not happen, and notices that must not repeat - against a fake gh.

Controls
--------
1. reported-then-completed  : a PR reported as card-free IS landed on a later tick once its card
                              completes                          (acceptance 1)
2. no repeat notice         : a PR that stays card-free is announced once, then never again
                              (acceptance 2)
3. never merge a non-done card : the completion contract must not regress (acceptance 3)
4. bare "PR #28" repo       : resolved against the repo that actually has #28 OPEN, not the
                              simulation's long-merged #28
5. PR body names the card   : the 'pr-body' link lands (it was dead code: resolved, then skipped)
6. head branch names the card : the 'branch' link lands
7. --dry-run                : prints "would merge", merges nothing, records nothing as merged
8. closed/merged reported PR : bookkeeping is dropped instead of being retried forever
9. landing reported in stdout : a landing writes NO card comment (option 2)
10. DISCUSSED PR             : a card that merely mentions another card's PR in prose does NOT
                              adopt it                                  (association acceptance)
11. branch_name match        : a card whose branch_name IS the PR head resolves to it
12. prose branch mismatch    : a prose-named PR on another branch is REPORTED, not adopted
13. unclaimed report fires   : regression control for the t_862bb875 fix
14. done card, PR still open : the board/develop divergence is reported once
15. named-branch theft guard : naming another card's branch does not steal its PR; the card's own
                              PR url still wins
21. done-card self-heal      : a DONE card with an open, green, approved PR IS merged, the card
                              stays done and the landing is recorded      (acceptance a)
22. done card, no marker     : a DONE card with an open PR and NO approval comment is NOT merged,
                              says why once, and the PR is still open after (acceptance b)
23. done card, PR merged     : a DONE card whose PR is already merged is a no-op, not an error
                                                                         (acceptance c)
24. summary is not a marker  : a DONE card whose latest run summary CLAIMS an approval it does not
                              carry is reported as a gap and never merged (the t_cadaca1e shape)
25. widening is done-only    : todo/ready/blocked cards are never merged, even green and approved
26. wording is not a claim   : a summary that DOCUMENTS the marker is not read as a claimed approval
27. marker author is a reviewer : a worker's marker on its OWN card does not merge and says who
                              wrote it; a reviewer's marker at the head does   (t_ccdce799 shape)
"""

from __future__ import annotations

import contextlib
import datetime
import io
import json
import sqlite3
import sys
import tempfile
from pathlib import Path

HERE = Path(__file__).resolve().parent
sys.path.insert(0, str(HERE))
import auto_lander as L  # noqa: E402

DESKTOP = "takethispie/GeneLife.Desktop"
SIM = "takethispie/GeneLife"

# The queue the real lander writes (`landed-queue.jsonl` beside auto_lander.py) is LIVE STATE: the
# cron's landed_apply.py consumes it. Every control redirects L.LANDED_QUEUE into its own temp dir,
# and main() proves the real file is byte-identical before and after a full suite run (control 21).
REAL_LANDED_QUEUE = L.LANDED_QUEUE

failures: list[str] = []


def check(cond: bool, label: str) -> None:
    if cond:
        print(f"  ok   {label}")
    else:
        print(f"  FAIL {label}")
        failures.append(label)


# --------------------------------------------------------------------------------------------
# fake gh
# --------------------------------------------------------------------------------------------
class World:
    def __init__(self) -> None:
        self.prs: dict[str, dict] = {}
        self.merged: list[str] = []
        self.comments: list[list[str]] = []
        self.comment_fails = False
        # `gh api repos/<repo>/compare/<base>...<head>` payload per spec, and the paths that still
        # exist on the base branch (the contents endpoint answers 200 for those, 404 otherwise).
        self.compare: dict[str, dict] = {}
        self.existing: set[str] = set()

    def add(self, repo: str, number: int, **kw) -> str:
        url = f"https://github.com/{repo}/pull/{number}"
        row = {"number": number, "url": url, "repo": repo, "state": "OPEN",
               "mergeable": "MERGEABLE", "mergeStateStatus": "CLEAN",
               "headRefOid": "a" * 40, "baseRefName": "develop", "body": "",
               "headRefName": "", "title": f"PR {number}"}
        row.update(kw)
        self.prs[url] = row
        return url


class Result:
    def __init__(self, rc: int, out: str = "", err: str = "") -> None:
        self.returncode, self.stdout, self.stderr = rc, out, err


def make_run(world: World):
    def _run(cmd, timeout: int = 120):  # noqa: ARG001
        if cmd[0] == "hermes":
            world.comments.append(list(cmd))
            if world.comment_fails:
                return Result(1, "", "delegate_task child contexts cannot mutate Kanban tasks via the CLI")
            return Result(0)
        args = list(cmd[1:])
        if args and args[0] == "pr":
            args = args[1:]
        sub = args[0] if args else ""
        if sub == "list":
            repo = args[args.index("--repo") + 1]
            state = args[args.index("--state") + 1]
            rows = [{k: p.get(k) for k in ("number", "url", "body", "headRefName", "title",
                                           "baseRefName", "state", "createdAt")}
                    for p in world.prs.values()
                    if p["repo"] == repo and p["state"].lower() == state]
            return Result(0, json.dumps(rows))
        if sub == "view":
            p = world.prs.get(args[1])
            if p is None:
                return Result(1, "", "GraphQL: Could not resolve to a PullRequest with the number of X.")
            keys = ("state", "mergeable", "mergeStateStatus", "headRefOid", "baseRefName")
            out = {k: p[k] for k in keys}
            out["files"] = p.get("files", [])
            out["headRefName"] = p.get("headRefName", "")
            return Result(0, json.dumps(out))
        if sub == "checks":
            p = world.prs[args[1]]
            names = L.REQUIRED_CHECKS.get(p["repo"], [])
            return Result(0, json.dumps([{"name": n, "state": "SUCCESS"} for n in names]))
        if sub == "api":
            target = args[1] if len(args) > 1 else ""
            if "/compare/" in target:
                key = target.split("/compare/", 1)[1]
                spec = world.compare.get(key)
                if spec is None:
                    return Result(1, "", "Not Found")
                return Result(0, json.dumps(spec))
            if "/contents/" in target:
                path = target.split("/contents/", 1)[1].split("?", 1)[0]
                if path in world.existing:
                    return Result(0, json.dumps({"path": path}))
                return Result(1, "", "Not Found")
            return Result(1, "", f"unhandled api call: {target}")
        if sub == "merge":
            p = world.prs[args[1]]
            p["state"] = "MERGED"
            world.merged.append(args[1])
            return Result(0, "merged")
        return Result(1, "", f"fake gh: unhandled {' '.join(cmd)}")
    return _run


# --------------------------------------------------------------------------------------------
# fake board
# --------------------------------------------------------------------------------------------
def make_db(tmp: Path, cards: list[dict], comments=(), events=()) -> Path:
    db = tmp / "kanban.db"
    con = sqlite3.connect(db)
    con.execute("CREATE TABLE tasks (id TEXT PRIMARY KEY, title TEXT, assignee TEXT, status TEXT,"
                " body TEXT, workspace_path TEXT, branch_name TEXT)")
    con.execute("CREATE TABLE task_comments (id INTEGER PRIMARY KEY AUTOINCREMENT, task_id TEXT,"
                " author TEXT, body TEXT)")
    con.execute("CREATE TABLE task_events (id INTEGER PRIMARY KEY AUTOINCREMENT, task_id TEXT,"
                " kind TEXT, payload TEXT)")
    # Only the columns the lander's summary diagnostic reads: a run summary is a CLAIM about an
    # approval, never the marker itself, so the fixture needs no more of task_runs' real shape.
    con.execute("CREATE TABLE task_runs (id INTEGER PRIMARY KEY AUTOINCREMENT, task_id TEXT,"
                " summary TEXT)")
    for c in cards:
        con.execute("INSERT INTO tasks VALUES (?,?,?,?,?,?,?)",
                    (c["id"], c.get("title", "card " + c["id"]), c.get("assignee", "main-dev"),
                     c["status"], c.get("body", ""), c.get("workspace_path", ""),
                     c.get("branch_name", "")))
    for tid, author, body in comments:
        con.execute("INSERT INTO task_comments (task_id, author, body) VALUES (?,?,?)",
                    (tid, author, body))
    for tid, kind, payload in events:
        con.execute("INSERT INTO task_events (task_id, kind, payload) VALUES (?,?,?)",
                    (tid, kind, payload))
    con.commit()
    con.close()
    return db


def add_run(db: Path, task_id: str, summary: str) -> None:
    """Append a run row carrying `summary` - the shape of a worker's completion handoff."""
    con = sqlite3.connect(db)
    con.execute("INSERT INTO task_runs (task_id, summary) VALUES (?,?)", (task_id, summary))
    con.commit()
    con.close()


def card_status(db: Path, task_id: str) -> str:
    con = sqlite3.connect(db)
    try:
        row = con.execute("SELECT status FROM tasks WHERE id = ?", (task_id,)).fetchone()
    finally:
        con.close()
    return str(row[0]) if row else ""


def set_status(db: Path, task_id: str, status: str) -> None:
    con = sqlite3.connect(db)
    con.execute("UPDATE tasks SET status = ? WHERE id = ?", (status, task_id))
    con.commit()
    con.close()


def _stamp_repo(db: Path, world: "World") -> None:
    """Give every card the workspace_path of the world's single OPEN-PR repo.

    A card with no workspace_path (and no repo hint in its branch/text) resolves to the SIM repo,
    so a Desktop PR is then refused by the lander's same-repo guard - and 15 controls failed for
    that harness omission rather than for a lander bug (t_c7e9b511). The OPEN PRs are the only
    reliable repo evidence: a merged fixture in another repo must not make it ambiguous.
    """
    repos = {p["repo"] for p in world.prs.values()
             if p.get("repo") and str(p.get("state", "OPEN")).upper() == "OPEN"}
    if len(repos) != 1:
        return
    (repo,) = repos
    con = sqlite3.connect(db)
    try:
        con.execute("UPDATE tasks SET workspace_path = ?",
                    (f"/x/workspaces/{repo.split('/')[-1]}",))
        con.commit()
    finally:
        con.close()


def tick(db: Path, world: World, state: dict | None = None, dry: bool = False,
         approve: bool = True):
    """One lander run against the fake world. Returns (stdout, state after).

    `approve` writes the tech-leader's `REVIEW-APPROVED <head>` comment on every card before the
    run, because the lander has required one since the review-gate change: without it EVERY merge
    test would pass vacuously by merging nothing. Tests about the gate itself pass approve=False.
    """
    L.BOARD_DB = db
    _stamp_repo(db, world)
    if approve:
        heads = {str(p.get("headRefOid")) for p in world.prs.values() if p.get("headRefOid")}
        con = sqlite3.connect(db)
        try:
            for (tid,) in con.execute("SELECT id FROM tasks").fetchall():
                for sha in heads:
                    con.execute("INSERT INTO task_comments (task_id, author, body) VALUES (?,?,?)",
                                (tid, "tech-leader", f"REVIEW-APPROVED {sha}"))
            con.commit()
        finally:
            con.close()
    tmp = db.parent
    L.STATE_FILE = tmp / "state.json"
    # Isolate the landing queue exactly like STATE_FILE: a landing control must never append its
    # fixture rows to the deployed/live landed-queue.jsonl that the cron consumes (t_1f22b1c4).
    L.LANDED_QUEUE = tmp / "landed-queue.jsonl"
    if state is not None:
        L.STATE_FILE.write_text(json.dumps(state), encoding="utf-8")
    L.run = make_run(world)
    L.gh_bin = lambda: sys.executable
    sys.argv = ["auto_lander.py"] + (["--dry-run"] if dry else [])
    buf = io.StringIO()
    with contextlib.redirect_stdout(buf):
        rc = L.main()
    assert rc == 0, f"lander returned {rc}"
    try:
        after = json.loads(L.STATE_FILE.read_text(encoding="utf-8"))
    except Exception:
        after = {}
    return buf.getvalue(), after


# --------------------------------------------------------------------------------------------
# controls
# --------------------------------------------------------------------------------------------
def t1_reported_then_completed() -> None:
    print("1. a PR reported as card-free is landed once its card completes")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(DESKTOP, 101, headRefName="feat/godot-dev/day-ribbon-server-clock",
                        title="feat: day ribbon")
        db = make_db(tmp,
                     [{"id": "t_card1", "status": "running"}],
                     comments=[("t_card1", "godot-dev", "Implemented → PR #101 (base develop).")])
        out1, st1 = tick(db, world)
        check("match NO card" in out1 and url in out1, "tick 1 announces the card-free PR")
        check(world.merged == [], "tick 1 merges nothing")
        check(st1.get("unclaimed:" + url) == "reported", "tick 1 records it as reported")

        out2, st2 = tick(db, world, st1)
        check(out2.strip() == "", f"tick 2 is silent (got {out2.strip()[:60]!r})")
        check(world.merged == [], "tick 2 still merges nothing while the card is not done")

        set_status(db, "t_card1", "done")
        out3, st3 = tick(db, world, st2)
        check(world.merged == [url], "tick 3 LANDS the PR after the card completes")
        check("merged PR #" in out3 and url in out3, "tick 3 reports the merge with its url")
        check(st3.get(url) == "merged", "tick 3 records the PR as merged")
        check("unclaimed:" + url not in st3, "tick 3 drops the reported bookkeeping")
        # The landing queue must be the temp one, or control 21 would pass vacuously by never
        # exercising record_landing() at all.
        q = tmp / "landed-queue.jsonl"
        check(q.exists() and url in q.read_text(encoding="utf-8"),
              "tick 3 queues the landing in the TEMP landed-queue.jsonl")

        out4, _ = tick(db, world, st3)
        check(out4.strip() == "", "tick 4 is silent again (no repeat, nothing to do)")


def t2_no_repeat_notice() -> None:
    print("2. a PR that stays card-free is announced exactly once")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 202, title="PO-direct change, no card")
        db = make_db(tmp, [{"id": "t_unrelated", "status": "done"}])
        notices = 0
        state = None
        for _ in range(5):
            out, state = tick(db, world, state)
            if "match NO card" in out:
                notices += 1
        check(notices == 1, f"announced exactly once over 5 ticks (got {notices})")
        check(world.merged == [], "never merged (no card, no contract)")
        check(state.get("unclaimed:" + url) == "reported", "still recorded as reported")


def t3_never_merge_non_done() -> None:
    print("3. a RUNNING card is never merged; a REVIEW card with the marker is")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 203, title="work in flight")
        db = make_db(tmp, [{"id": "t_running", "status": "running"}],
                     comments=[("t_running", "main-dev", "PR #203 open, CI green, ready.")])
        state = None
        for _ in range(4):
            _, state = tick(db, world, state)
        check(world.merged == [], "card in `running` is never merged")

        # `review` is the workflow's landing state (worker -> review -> tech-leader approval ->
        # merge). The old control asserted the OPPOSITE - "a card in review is never merged" -
        # because the lander once landed only `done`; that expectation is what rotted (t_c7e9b511).
        # The invariant that still holds is the one above: `running` work is never merged.
        set_status(db, "t_running", "review")
        _, state = tick(db, world, state)
        check(world.merged == [url], "a card in `review` WITH the approval marker lands")
        check(state.get(url) == "merged", "and is recorded as merged")


def t4_bare_number_repo() -> None:
    print("4. a bare 'PR #28' resolves to the repo that actually has #28 open")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        want = world.add(DESKTOP, 28, headRefName="fix/godot-dev/map-fills-screen-zoom-clamp",
                         title="fix(client): map fills the screen")
        # the simulation's #28 exists but is long merged (not open) - the old trap
        world.add(SIM, 28, state="MERGED", title="Feature/barebone work")
        db = make_db(tmp, [{"id": "t_map", "status": "done", "workspace_path": "/x/workspaces/t_map"}],
                     comments=[("t_map", "godot-dev", "Implemented on branch "
                               "`fix/godot-dev/map-fills-screen-zoom-clamp` -> PR #28.")])
        out, state = tick(db, world)
        check(world.merged == [want], f"merged the CLIENT PR #28 (merged={world.merged})")
        check(not any(f"/{SIM}/pull/28" == u for u in world.merged), "did not touch the sim's #28")


def t5_pr_body_link() -> None:
    print("5. a PR whose BODY names the card is landed (this source used to be dead code)")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(DESKTOP, 30, body="Card t_body1. Fixes the thing.",
                        headRefName="fix/godot-dev/thing", title="fix: thing")
        db = make_db(tmp, [{"id": "t_body1", "status": "done"}])  # no comment, no receipt
        out, state = tick(db, world)
        check(world.merged == [url], f"landed via the PR body (merged={world.merged})")
        check(state.get(url) == "merged", "recorded as merged")


def t6_branch_link() -> None:
    print("6. a PR whose head BRANCH is named on the card is landed")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 204, headRefName="feat/main-dev/phase-spread",
                        title="perf(sim): phase-spread")
        db = make_db(tmp, [{"id": "t_branch1", "status": "done"}],
                     comments=[("t_branch1", "main-dev",
                                "Landed on `feat/main-dev/phase-spread` (opened the PR, CI green).")])
        out, state = tick(db, world)
        check(world.merged == [url], f"landed via the head-branch link (merged={world.merged})")


def t7_dry_run() -> None:
    print("7. --dry-run prints what it would merge and merges nothing")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 205, title="dry run target")
        db = make_db(tmp, [{"id": "t_dry", "status": "done"}],
                     comments=[("t_dry", "main-dev", "PR #205 (base develop, green).")])
        out, state = tick(db, world, dry=True)
        check("would merge " + url in out, "prints 'would merge'")
        check(world.merged == [], "merged nothing")
        check(state.get(url) != "merged", "recorded nothing as merged")

        # a reported PR that is now claimable must also only be *would*-merged
        tmp2 = Path(tempfile.mkdtemp())
        world2 = World()
        url2 = world2.add(SIM, 206, headRefName="feat/x/y-slug", title="reported then dry")
        db2 = make_db(tmp2, [{"id": "t_dry2", "status": "running"}])
        _, st = tick(db2, world2)
        set_status(db2, "t_dry2", "done")
        con = sqlite3.connect(db2)
        con.execute("INSERT INTO task_comments (task_id, author, body) VALUES (?,?,?)",
                    ("t_dry2", "main-dev", "on branch feat/x/y-slug"))
        con.commit()
        con.close()
        out2, st2 = tick(db2, world2, st, dry=True)
        check(world2.merged == [], "dry-run over a reported PR merges nothing")
        check("would merge " + url2 in out2, "dry-run names the reported PR it would merge")


def t8_reported_then_gone() -> None:
    print("8. a reported PR that closes without a card has its bookkeeping dropped")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(DESKTOP, 25, title="stale")
        db = make_db(tmp, [{"id": "t_nobody", "status": "done"}])
        out1, st1 = tick(db, world)
        check(st1.get("unclaimed:" + url) == "reported", "reported once")
        world.prs[url]["state"] = "CLOSED"
        out2, st2 = tick(db, world, st1)
        check(out2.strip() == "", "closing is not news")
        check("unclaimed:" + url not in st2, "bookkeeping dropped, no endless retry")


def t9_landing_is_reported_in_stdout_only() -> None:
    print("9. a landing is announced in stdout and writes NO card comment (option 2)")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        # If any comment path still existed, this would make it fail loudly - so the run below also
        # proves the lander no longer reaches for the card at all.
        world.comment_fails = True
        url = world.add(SIM, 209, title="note target")
        db = make_db(tmp, [{"id": "t_note", "status": "done"}],
                     comments=[("t_note", "main-dev", "PR #209 (base develop, green).")])
        out, state = tick(db, world)
        check(world.merged == [url], "the merge itself still happens")
        check(f"Auto-landed: merged PR #209" in out, "the landing is announced in the summary")
        check("squash, branch deleted" in out, "with the details a board record would carry")
        check("card note FAILED" not in out, "and it no longer attempts a card note, so nothing can fail")
        check(state.get(url) == "merged", "the merge is still recorded in state")


def assoc(db: Path, world: World) -> tuple[dict, dict]:
    """The card->PR mapping candidates() builds - the association on its own, no tick/merge."""
    L.BOARD_DB = db
    _stamp_repo(db, world)
    L.STATE_FILE = db.parent / "state.json"
    L.run = make_run(world)
    L.gh_bin = lambda: sys.executable
    open_prs = L.open_develop_prs(sys.executable)
    return {c["task_id"]: c["pr_url"] for c in L.candidates(open_prs)}, open_prs


def assoc_unstamped(db: Path, world: World) -> tuple[dict, dict]:
    """candidates() with NO workspace_path stamping.

    `_stamp_repo` gives every card a repo-bearing path, which is right for most controls but hides
    the scratch-workspace defect (a card whose path names no repo). A control about THAT shape must
    keep the card's own path, so it uses this instead of `assoc`/`tick`.
    """
    L.BOARD_DB = db
    L.STATE_FILE = db.parent / "state.json"
    L.run = make_run(world)
    L.gh_bin = lambda: sys.executable
    open_prs = L.open_develop_prs(sys.executable)
    return {c["task_id"]: c["pr_url"] for c in L.candidates(open_prs)}, open_prs


def t10_discussed_pr_is_not_adopted() -> None:
    print("10. a card that merely DISCUSSES another card's PR does NOT adopt it")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 301, body="Card t_owner. Fixes the thing.", headRefName="feat/owner/x",
                        title="owned by t_owner")
        db = make_db(tmp, [
            {"id": "t_owner", "status": "done"},
            {"id": "t_talker", "status": "done",
             "body": ("Found while reviewing https://github.com/takethispie/GeneLife/pull/301 - "
                      "same bug class, but this card is about the lander, not that PR.")},
        ])
        mapping, _ = assoc(db, world)
        check(mapping.get("t_owner") == url, "the explicitly-named owner claims the PR")
        check("t_talker" not in mapping, "the card that merely discusses it adopts nothing")
        out, state = tick(db, world)
        check(world.merged == [url], "the PR still lands (via its real owner), not stranded")
        check(state.get(url) == "merged", "recorded as merged")


def t11_branch_name_field_match() -> None:
    print("11. a card whose branch_name IS the PR head resolves to that PR")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(DESKTOP, 302, headRefName="fix/godot-dev/thing", title="fix: thing")
        db = make_db(tmp, [{"id": "t_bf", "status": "done",
                            "branch_name": "fix/godot-dev/thing"}])
        mapping, _ = assoc(db, world)
        check(mapping.get("t_bf") == url, "resolved from the exact branch_name field")
        out, state = tick(db, world)
        check(world.merged == [url], "and it lands")


def t12_prose_branch_mismatch() -> None:
    print("12. a prose-named PR on a DIFFERENT branch is reported as a mismatch, not adopted")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 303, headRefName="feat/other/elsewhere", title="someone else's PR")
        db = make_db(tmp, [{"id": "t_mis", "status": "done",
                            "branch_name": "feat/mine/card-branch",
                            "body": "Reported as PR #303, I believe."}])
        out, state = tick(db, world)
        check(world.merged == [], "nothing merged (the PR is on another branch)")
        check("IGNORED" in out and url in out, "the mismatch is reported")
        check(f"mismatch:t_mis:{url}" in state, "recorded once under a mismatch key")


def t13_unclaimed_report_fires() -> None:
    print("13. the unclaimed-PR report still fires (regression of the t_862bb875 fix)")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(DESKTOP, 404, title="PO-direct, no card behind it")
        db = make_db(tmp, [{"id": "t_none", "status": "done"}])
        L.BOARD_DB = db
        L.run = make_run(world)
        L.gh_bin = lambda: sys.executable
        entries = L.open_prs_without_a_card(L.open_develop_prs(sys.executable), set())
        check(any(url in e for e in entries), "an open develop PR with no card is named")
        out, state = tick(db, world)
        check("match NO card" in out and url in out, "the tick announces it")


def t14_stale_done_card_pr_open() -> None:
    print("14. a done card whose PR is still OPEN after N hours is reported (board/develop divergence)")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 405, title="finished but unlanded", mergeStateStatus="BLOCKED",
                        createdAt="2026-11-01T00:00:00Z")
        db = make_db(tmp, [{"id": "t_stale", "status": "done"}],
                     comments=[("t_stale", "main-dev", "PR #405 (base develop, green).")])
        out, state = tick(db, world)
        check(world.merged == [], "nothing merged (the PR is stuck)")
        check("board says landed, develop does not have it" in out and url in out,
              "the divergence is reported")
        check(state.get("stale:" + url) == "reported", "recorded as reported once")
        out2, _ = tick(db, world, state)
        check("board says landed" not in out2, "and it does not repeat")


def t15_named_branch_cannot_steal_owned_pr() -> None:
    print("15. a card naming another branch does NOT adopt that branch's PR; its own URL still wins")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        other = world.add(SIM, 501, body="Card t_ownA. Conflicts with the other work.",
                          headRefName="feat/conflicting/other", title="other card's PR")
        mine = world.add(SIM, 502, headRefName="feat/mine/mine", title="my own PR")
        db = make_db(tmp, [
            {"id": "t_ownA", "status": "done"},
            {"id": "t_me", "status": "done",
             "body": ("Blocked on branch feat/conflicting/other for now. My own change is "
                      "https://github.com/takethispie/GeneLife/pull/502.")},
        ])
        mapping, _ = assoc(db, world)
        check(mapping.get("t_ownA") == other, "the stated owner keeps its PR")
        check(mapping.get("t_me") == mine, "the mentioning card resolves to its OWN url, not the branch")


def t16_inflight_card_is_not_card_free() -> None:
    print("16. an in-flight card's PR is NOT reported card-free (no false alarm on running work)")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        mine = world.add(DESKTOP, 601, headRefName="fix/inflight/thing", title="work in progress")
        orphan = world.add(DESKTOP, 602, headRefName="fix/orphan/thing", title="truly card-free")
        # The PR #44 shape: the card was dispatched to a SCRATCH workspace, so it has no branch_name
        # at all - only the PR body names it. This is the case the branch check cannot see.
        scratch = world.add(DESKTOP, 603, headRefName="fix/scratch/thing", title="scratch card PR",
                            body="Card `t_abc12345`. Work in progress.")
        db = make_db(tmp, [{"id": "t_run", "status": "running",
                            "branch_name": "fix/inflight/thing"},
                           {"id": "t_abc12345", "status": "running"}])
        L.BOARD_DB = db
        L.run = make_run(world)
        L.gh_bin = lambda: sys.executable
        entries = L.open_prs_without_a_card(L.open_develop_prs(sys.executable), set(),
                                            L.card_branches_all())
        check(not any(mine in e for e in entries),
              "a RUNNING card's PR is not reported (in flight, not missing)")
        check(not any(scratch in e for e in entries),
              "a scratch-workspace card's PR is not reported (no branch_name; body states the card)")
        check(any(orphan in e for e in entries),
              "a genuinely card-free PR is still reported (the alarm is not dead)")
        check("fix/inflight/thing" in L.card_branches_all(),
              "the branch set is read from cards in ANY status")


def t17_review_gate_requires_approval() -> None:
    print("17. a green, mergeable PR is NOT merged without a tech-leader REVIEW-APPROVED <head>")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 700, headRefName="fix/main-dev/gated", title="fix: gated work",
                        headRefOid="b" * 40)
        db = make_db(tmp, [{"id": "t_gate", "status": "review",
                            "branch_name": "fix/main-dev/gated"}])
        out, st = tick(db, world, approve=False)
        check(world.merged == [], f"no approval -> not merged (merged={world.merged})")
        check("no tech-leader approval" in out, "the wait is reported, not silent")
        check(st.get(url) != "merged", "not recorded as merged")

        con = sqlite3.connect(db)  # an approval of a DIFFERENT commit must not land this one
        con.execute("INSERT INTO task_comments (task_id, author, body) VALUES (?,?,?)",
                    ("t_gate", "tech-leader", "REVIEW-APPROVED " + "c" * 40))
        con.commit()
        con.close()
        out2, st2 = tick(db, world, st, approve=False)
        check(world.merged == [], "approval of another SHA does not authorise this head")

        con = sqlite3.connect(db)  # the correct head, as a prefix, is what unlocks the merge
        con.execute("INSERT INTO task_comments (task_id, author, body) VALUES (?,?,?)",
                    ("t_gate", "tech-leader", "REVIEW-APPROVED " + "b" * 40))
        con.commit()
        con.close()
        out3, st3 = tick(db, world, st2, approve=False)
        check(world.merged == [url], f"approved head -> merged (merged={world.merged})")
        check(st3.get(url) == "merged", "recorded as merged")


def t18_stale_branch_does_not_veto_title() -> None:
    print("18. a stale/synthesised branch_name does NOT veto a PR whose TITLE names the card (Desktop #88)")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(DESKTOP, 88, headRefName="fix/godot-dev/capture-map-road-pass",
                        title="fix(client): no road linework over 31% (t_64c290e0)")
        # The dispatcher's shape: a scratch board path (names no repo) + a branch stamped from the
        # TRUNCATED card title, which the worker never pushed.
        scratch = "/x/AppData/Local/hermes/kanban/boards/genelife/workspaces/t_64c290e0"
        db = make_db(tmp, [{"id": "t_64c290e0", "status": "review",
                            "branch_name": "chore/godot-dev/no-road-linework-even-over-the-31",
                            "workspace_path": scratch}])
        mapping, open_prs = assoc_unstamped(db, world)
        check(mapping.get("t_64c290e0") == url,
              f"the PR title claims the card despite the stale branch (mapping={mapping})")
        check(any(c[0] == "t_64c290e0" for c in getattr(L, "STALE_BRANCH_CLAIMS", [])),
              "the stale branch column is reported, not silently ignored")
        entries = L.open_prs_without_a_card(open_prs, set(mapping.values()), L.card_branches_all())
        check(not any(url in e for e in entries), "the Desktop PR is NOT reported card-free")
        # the full tick still lands it (a title claim is as landable as a branch claim)
        out, state = tick(db, world)
        check(world.merged == [url], f"and it lands (merged={world.merged})")


def t19_repo_of_card_does_not_guess() -> None:
    print("19. repo_of_card() does NOT default a scratch card to the simulation repo")
    scratch = "C:/Users/x/AppData/Local/hermes/kanban/boards/genelife/workspaces/t_19a305ae"
    check(L.repo_of_card(scratch, "chore/tech-leader/some-slug", "") is None,
          "a board path + a synthesised branch name no repo (was: the sim repo)")
    check(L.repo_of_card(scratch, "fix/x/y", "repo: takethispie/GeneLife.Desktop") == DESKTOP,
          "an explicit 'repo:' hint still wins")
    check(L.repo_of_card("/g/dev/GeneLife.Desktop/.worktrees/t_x", "", "") == DESKTOP,
          "a Desktop worktree path resolves to the client repo")
    check(L.repo_of_card("/g/dev/GeneLife/.worktrees/t_x", "", "") == SIM,
          "a sim worktree path still resolves to the simulation repo")


def t20_dry_run_names_unclaimed_pr() -> None:
    print("20. --dry-run NAMES an unclaimed open develop PR instead of printing nothing")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(DESKTOP, 91, headRefName="fix/godot-dev/po-direct", title="PO-direct, no card")
        db = make_db(tmp, [{"id": "t_none", "status": "done"}])
        out, state = tick(db, world, dry=True)
        check("match NO card" in out and url in out, f"--dry-run names it (out={out.strip()[:70]!r})")
        check(world.merged == [], "and merges nothing")


def t21_done_card_self_heals() -> None:
    print("21. a DONE card with an open, green, approved PR IS self-healed (merged; card stays done)")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 800, headRefName="chore/main-dev/self-heal-a-card",
                        title="chore(process): self-heal (t_self1)")
        # The shape that stranded sim #246/#248: the worker COMPLETED the card, then the PR merged
        # by hand - or never. `reopen-review` refuses a done card, so only this path can land it.
        db = make_db(tmp, [{"id": "t_self1", "status": "done",
                            "branch_name": "chore/main-dev/self-heal-a-card"}])
        out, state = tick(db, world)
        check(world.merged == [url], f"the stranded PR is merged in one pass (merged={world.merged})")
        check(card_status(db, "t_self1") == "done",
              "the card is left done: self-healing never reopens or re-completes it")
        q = tmp / "landed-queue.jsonl"
        lines = ([json.loads(x) for x in q.read_text(encoding="utf-8").splitlines() if x.strip()]
                 if q.exists() else [])
        check(len(lines) == 1 and lines[0].get("pr_url") == url,
              f"exactly one landing is recorded in the queue (got {len(lines)})")
        check(bool(lines) and lines[0].get("status_at_merge") == "done",
              "the landing records the status it healed (done)")
        check("Auto-landed" in out and url in out, "the landing is announced in the summary")
        out2, _ = tick(db, world, state)
        check(out2.strip() == "", f"the next tick is silent (got {out2.strip()[:60]!r})")


def t22_done_card_without_marker() -> None:
    print("22. a DONE card with an open PR and NO approval comment is NOT merged, and says why once")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 801, headRefName="fix/main-dev/no-marker",
                        title="fix: unapproved (t_nom1)")
        db = make_db(tmp, [{"id": "t_nom1", "status": "done",
                            "branch_name": "fix/main-dev/no-marker"}])
        out, state = tick(db, world, approve=False)
        check(world.merged == [], f"nothing merged (merged={world.merged})")
        check("no tech-leader approval" in out and url in out,
              "the missing REVIEW-APPROVED marker is reported, not silent")
        check(str(world.prs[url]["state"]) == "OPEN", "the PR is still OPEN afterwards")
        out2, _ = tick(db, world, state, approve=False)
        check("no tech-leader approval" not in out2, "the note is reported once, not every tick")


def t23_done_card_pr_already_merged() -> None:
    print("23. a DONE card whose PR is ALREADY merged is a no-op, not an error")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 802, state="MERGED", title="already landed (t_done2)")
        db = make_db(tmp, [{"id": "t_done2", "status": "done",
                            "body": f"Landed as deadbee via {url}."}])
        out, state = tick(db, world)
        check(world.merged == [], "nothing is merged twice")
        check(out.strip() == "", f"no problem line, no error (got {out.strip()[:80]!r})")
        check(state.get(url) == "merged", "the PR is recorded as merged, silently")


def t24_summary_is_not_a_marker() -> None:
    print("24. an approval that exists ONLY in a run summary is reported as a gap, never merged")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        url = world.add(SIM, 803, headRefName="fix/main-dev/summary-claim",
                        title="fix: summary claimed (t_sum1)")
        db = make_db(tmp, [{"id": "t_sum1", "status": "done",
                            "branch_name": "fix/main-dev/summary-claim"}])
        # t_cadaca1e: the run summary said "Review and approved at head f3b835b" and NO
        # REVIEW-APPROVED comment existed. The gate must not accept the prose - but the gap must
        # be visible, which is the whole point of this control.
        add_run(db, "t_sum1", "Reviewed and approved at head f3b835b (PR #803, base develop).")
        out, state = tick(db, world, approve=False)
        check(world.merged == [], f"a summary authorises nothing (merged={world.merged})")
        check("CLAIM a review approval" in out and "t_sum1" in out,
              f"the summary-only approval is reported (out={out.strip()[:90]!r})")
        check(str(world.prs[url]["state"]) == "OPEN", "the PR is still OPEN afterwards")
        out2, state2 = tick(db, world, state, approve=False)
        check("CLAIM a review approval" not in out2, "reported once, not every tick")

        # The WRITTEN marker (not the prose) is what unlocks the merge.
        con = sqlite3.connect(db)
        con.execute("INSERT INTO task_comments (task_id, author, body) VALUES (?,?,?)",
                    ("t_sum1", "tech-leader", "REVIEW-APPROVED " + "a" * 40))
        con.commit()
        con.close()
        out3, state3 = tick(db, world, state2, approve=False)
        check(world.merged == [url], f"the comment unlocks it (merged={world.merged})")
        check(card_status(db, "t_sum1") == "done", "and the done card is still left done")


def t26_summary_wording_is_not_a_claim() -> None:
    print("26. a summary that merely DOCUMENTS the marker is not treated as a claimed approval")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        world.add(SIM, 804, headRefName="chore/main-dev/doc-wording",
                  title="chore(process): document the workflow (t_doc1)")
        db = make_db(tmp, [{"id": "t_doc1", "status": "done",
                            "branch_name": "chore/main-dev/doc-wording"}])
        # The exact shape that fired on the LIVE board the first time this ran: two done cards
        # whose summaries DESCRIBE the gate ("the REVIEW-APPROVED <full head sha> marker",
        # "reaches the REVIEW-APPROVED gate"). Neither claims an approval, so neither is a gap -
        # a diagnostic that cries wolf is worse than none.
        add_run(db, "t_doc1", "Documented running->review->done, with the REVIEW-APPROVED <full "
                              "head sha> marker, the lander merge condition, and the deploy step.")
        out, _ = tick(db, world, approve=False)
        check("CLAIM a review approval" not in out,
              f"the wording alone is not a claim (out={out.strip()[:80]!r})")
        check(world.merged == [], "and it does not merge anything")


def t27_approval_must_come_from_a_reviewer() -> None:
    print("27. a REVIEW-APPROVED marker counts only when a REVIEWER wrote it, not the card's worker")
    # (d) the reviewer set is a NAMED, non-empty constant - not an inline string in the gate. An
    # allowlist that nobody is in (or everybody is) is the same bug as no author check at all, and
    # a literal buried in attempt() cannot be audited by a reviewer.
    allow = getattr(L, "REVIEWER_ALLOWLIST", None)
    check(isinstance(allow, frozenset) and len(allow) > 0,
          f"REVIEWER_ALLOWLIST is a named, non-empty constant (got {allow!r})")
    check("tech-leader" in (allow or ()), "the tech-leader is a reviewer")
    # An operator/reviewer MAY approve a card it is assigned: BOARD.md documents the tech-leader
    # reviewing its own cards as the review of last resort, and disqualifying that pair made every
    # tech-leader-assigned card unmergeable. A WORKER approving its own card is the hole, always.
    check(L.is_reviewer("tech-leader", "tech-leader"),
          "a tech-leader card IS approvable by the tech-leader (BOARD.md review of last resort)")
    check(not L.is_reviewer("main-dev", "main-dev"),
          "a worker may never approve its own card")
    check(not L.is_reviewer("", "main-dev"), "an unknown author is never a reviewer")

    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        head = "d" * 40
        url = world.add(SIM, 900, headRefName="chore/main-dev/self-approved",
                        title="chore(process): self-approved (t_selfapp)", headRefOid=head)
        db = make_db(tmp, [{"id": "t_selfapp", "status": "review", "assignee": "main-dev",
                            "branch_name": "chore/main-dev/self-approved"}])
        con = sqlite3.connect(db)
        # The t_ccdce799 shape: the card's OWN worker posts the marker, and it opens with the words
        # "Independent review" - which is exactly why the wording must not be what the gate reads.
        con.execute("INSERT INTO task_comments (task_id, author, body) VALUES (?,?,?)",
                    ("t_selfapp", "main-dev", f"Independent review: REVIEW-APPROVED {head}"))
        con.commit()
        con.close()
        out, st = tick(db, world, approve=False)
        check(world.merged == [],
              f"a worker-authored marker on its own card does NOT merge (merged={world.merged})")
        check("authored by 'main-dev'" in out,
              f"the diagnostic NAMES the author (out={out.strip()[:120]!r})")
        check("cannot approve its own work" in out,
              "and says why it was ignored (silent ignoring would look like 'no approval yet')")
        check(str(world.prs[url]["state"]) == "OPEN", "the PR is still OPEN afterwards")
        out2, _ = tick(db, world, st, approve=False)
        check("authored by 'main-dev'" not in out2, "the diagnostic is reported once, not every tick")

        # A non-assignee outside the allowlist is still not a reviewer: no bot approves its producer.
        con = sqlite3.connect(db)
        con.execute("INSERT INTO task_comments (task_id, author, body) VALUES (?,?,?)",
                    ("t_selfapp", "landing-bot", f"REVIEW-APPROVED {head}"))
        con.commit()
        con.close()
        out3, st3 = tick(db, world, st, approve=False)
        check(world.merged == [], "a marker from a non-allowlisted author does not merge either")
        check("authored by 'landing-bot'" in out3 and "not a reviewer" in out3,
              "that author is named too, with the allowlist")

        # (b) the SAME head, approved by a reviewer, merges - and the landing records WHO approved,
        # so a merge's authority is auditable from the queue instead of inferable from a comment.
        con = sqlite3.connect(db)
        con.execute("INSERT INTO task_comments (task_id, author, body) VALUES (?,?,?)",
                    ("t_selfapp", "tech-leader", f"REVIEW-APPROVED {head}"))
        con.commit()
        con.close()
        out4, st4 = tick(db, world, st3, approve=False)
        check(world.merged == [url], f"a reviewer marker at the head DOES merge (merged={world.merged})")
        q = tmp / "landed-queue.jsonl"
        lines = ([json.loads(x) for x in q.read_text(encoding="utf-8").splitlines() if x.strip()]
                 if q.exists() else [])
        check(len(lines) == 1 and lines[0].get("approved_by") == "tech-leader",
              f"the landing records approved_by='tech-leader' (got {[l.get('approved_by') for l in lines]})")
        check("approved by tech-leader" in out4, "the merge line names the approving author")


def t29_stale_base_may_not_delete_a_merged_file() -> None:
    print("29. a STALE base may not delete a file develop still has - green checks do not cover it")
    # The live shape (2026-12-03): t_8710f338 was cut one minute before PR #257 landed, so its diff
    # deleted BuildingFloors.cs (48 lines) and its 196-line test while unit+admin-e2e stayed green
    # and the PR read CLEAN/MERGEABLE. Nothing in the gate noticed; a human did.
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        head = "e" * 40
        stale = {"merge_base_commit": {"sha": "1" * 40}, "base_commit": {"sha": "2" * 40}}
        current = {"merge_base_commit": {"sha": "2" * 40}, "base_commit": {"sha": "2" * 40}}
        f = "Genelife.Domain/Map/BuildingFloors.cs"
        url_stale = world.add(SIM, 950, headRefName="chore/main-dev/stale", headRefOid=head,
                              title="stale base deletes a merged file (t_stale1)",
                              files=[{"path": f, "changeType": "DELETED"}])
        world.compare["develop...chore/main-dev/stale"] = stale
        world.existing.add(f)
        # A REBASED branch deleting the same file on purpose must be allowed: deletion is legitimate.
        url_ok = world.add(SIM, 951, headRefName="chore/main-dev/rebased", headRefOid=head,
                           title="rebased deliberate delete (t_reb1)",
                           files=[{"path": f, "changeType": "DELETED"}])
        world.compare["develop...chore/main-dev/rebased"] = current
        # A stale branch that deletes NOTHING must be untouched: the check must not block ordinary work.
        url_nodel = world.add(SIM, 952, headRefName="chore/main-dev/stale-nodel", headRefOid=head,
                              title="stale, deletes nothing (t_stale2)", files=[])
        world.compare["develop...chore/main-dev/stale-nodel"] = stale
        db = make_db(tmp, [
            {"id": "t_stale1", "status": "review", "branch_name": "chore/main-dev/stale"},
            {"id": "t_reb1", "status": "review", "branch_name": "chore/main-dev/rebased"},
            {"id": "t_stale2", "status": "review", "branch_name": "chore/main-dev/stale-nodel"},
        ])
        out, state = tick(db, world)
        check(url_stale not in world.merged,
              f"the stale-base deletion is NOT merged (merged={[u.rsplit('/',1)[-1] for u in world.merged]})")
        check("STALE BASE" in out and f in out,
              f"the refusal names the file and says the base is behind (out={out.strip()[:140]!r})")
        check(url_ok in world.merged, "a rebased PR deleting the same file deliberately IS merged")
        check(url_nodel in world.merged, "a stale PR that deletes nothing is unaffected")
        # Reported once per state, like every other refusal: a repeating alarm gets ignored.
        out2, _ = tick(db, world, state)
        check("STALE BASE" not in out2, "the stale-base refusal is reported once, not every tick")


def t25_widening_is_done_only() -> None:
    print("25. todo/ready/blocked cards are NEVER merged, even green and approved (done-only widening)")
    with tempfile.TemporaryDirectory() as d:
        tmp = Path(d)
        world = World()
        urls = [world.add(SIM, 810 + i, headRefName=f"fix/main-dev/wip-{i}",
                          title=f"work in flight {i}") for i in range(3)]
        db = make_db(tmp, [
            {"id": "t_todo1", "status": "todo", "branch_name": "fix/main-dev/wip-0"},
            {"id": "t_ready1", "status": "ready", "branch_name": "fix/main-dev/wip-1"},
            {"id": "t_block1", "status": "blocked", "branch_name": "fix/main-dev/wip-2"},
        ])
        out, state = tick(db, world)  # tick() writes a valid approval for every card
        check(world.merged == [], f"no non-done/review card's PR is merged (merged={world.merged})")
        check(all(str(world.prs[u]["state"]) == "OPEN" for u in urls), "all three PRs are untouched")


def _queue_fingerprint(path: Path) -> tuple[bool, int, int, bytes]:
    """(exists, size, mtime_ns, bytes) of the LIVE landed-queue.jsonl, or (False, ...) if absent."""
    if not path.exists():
        return (False, 0, 0, b"")
    st = path.stat()
    return (True, st.st_size, st.st_mtime_ns, path.read_bytes())


def main() -> int:
    before = _queue_fingerprint(REAL_LANDED_QUEUE)
    for test in (t1_reported_then_completed, t2_no_repeat_notice, t3_never_merge_non_done,
                 t4_bare_number_repo, t5_pr_body_link, t6_branch_link, t7_dry_run,
                 t8_reported_then_gone, t9_landing_is_reported_in_stdout_only,
                 t10_discussed_pr_is_not_adopted, t11_branch_name_field_match,
                 t12_prose_branch_mismatch, t13_unclaimed_report_fires,
                 t14_stale_done_card_pr_open, t15_named_branch_cannot_steal_owned_pr,
                 t16_inflight_card_is_not_card_free, t17_review_gate_requires_approval,
                 t18_stale_branch_does_not_veto_title, t19_repo_of_card_does_not_guess,
                 t20_dry_run_names_unclaimed_pr, t21_done_card_self_heals,
                 t22_done_card_without_marker, t23_done_card_pr_already_merged,
                 t24_summary_is_not_a_marker, t25_widening_is_done_only,
                 t26_summary_wording_is_not_a_claim,
                 t27_approval_must_come_from_a_reviewer,
                 t29_stale_base_may_not_delete_a_merged_file):
        test()
    # Control 21: the live queue the cron's landed_apply.py consumes must be byte-identical after a
    # full suite run. Tests redirect L.LANDED_QUEUE per tick, so restore the real path first.
    L.LANDED_QUEUE = REAL_LANDED_QUEUE
    print("28. a full suite run leaves the live landed-queue.jsonl untouched")
    check(_queue_fingerprint(REAL_LANDED_QUEUE) == before,
          f"live queue unchanged ({REAL_LANDED_QUEUE})")
    print()
    if failures:
        print(f"FAILED {len(failures)} control(s):")
        for f in failures:
            print("  -", f)
        return 1
    print("All controls passed.")
    return 0


if __name__ == "__main__":
    sys.exit(main())