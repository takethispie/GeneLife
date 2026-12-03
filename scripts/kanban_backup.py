#!/usr/bin/env python3
"""kanban_backup.py — a WAL-safe daily snapshot of the GeneLife board, on a rolling window.

WHY THIS EXISTS
    `hermes kanban rm <id>` hard-deletes a task **and** every row that references it
    (`task_links`, `task_comments`, `task_events`, `task_runs` — see
    `hermes_cli/kanban_db.py::delete_task`). The board keeps no audit row for a deletion, so a card
    removed by mistake leaves nothing to inspect and nothing to restore from. That happened twice on
    2026-12-03: `t_7ca233fb` (the P2 wire design) and `t_f7475eed` (the ChunkTerrain.Dominant
    finding). A snapshot taken BEFORE the delete is the only way back.

WHY sqlite3's backup API AND NOT shutil.copy
    The board runs in WAL mode. Copying only `kanban.db` can capture a torn state or miss committed
    data still sitting in the -wal file. `Connection.backup()` is the online-backup API and is safe
    against a live writer.

DELETION DETECTION (why a rule alone was not enough)
    No log records who ran `rm`. So each run also compares the live board's task ids against the
    newest PREVIOUS snapshot and names every id that has disappeared. That turns an invisible delete
    into a line in this job's output — the only place the team can see it.

OUTPUT
    stdout is one line (the scheduler delivers it verbatim) plus one `deleted task` line per vanished
    card; exit 1 on failure so a broken backup is visible rather than silent.
"""
from __future__ import annotations

import datetime
import glob
import os
import sqlite3
import sys

BOARD = os.environ.get(
    "KANBAN_BOARD_DB",
    os.path.expanduser("~/AppData/Local/hermes/kanban/boards/genelife/kanban.db"),
)
DEST = os.environ.get(
    "KANBAN_BACKUP_DIR",
    os.path.expanduser("~/AppData/Local/hermes/kanban/backups"),
)
KEEP = 14


def task_ids(db: str) -> dict[str, str]:
    """id -> 'status: title' for every task in a board copy."""
    con = sqlite3.connect(f"file:{db}?mode=ro", uri=True, timeout=30)
    try:
        return {tid: f"{status}: {title}" for tid, status, title in
                con.execute("select id, status, title from tasks")}
    finally:
        con.close()


def main() -> int:
    if not os.path.exists(BOARD):
        print(f"kanban backup FAILED: no board at {BOARD}")
        return 1
    os.makedirs(DEST, exist_ok=True)

    # Previous snapshot BEFORE writing a new one — this is the comparison basis.
    prior = sorted(glob.glob(os.path.join(DEST, "genelife-*.db")))
    before = task_ids(prior[-1]) if prior else {}

    stamp = datetime.datetime.now().strftime("%Y%m%d-%H%M%S-%f")
    out = os.path.join(DEST, f"genelife-{stamp}.db")

    src = sqlite3.connect(f"file:{BOARD}?mode=ro", uri=True, timeout=30)
    dst = sqlite3.connect(out)
    try:
        src.backup(dst)
    finally:
        dst.close()
        src.close()

    # Verify the snapshot is readable and complete BEFORE pruning anything.
    con = sqlite3.connect(f"file:{out}?mode=ro", uri=True)
    try:
        tasks = con.execute("select count(*) from tasks").fetchone()[0]
        comments = con.execute("select count(*) from task_comments").fetchone()[0]
        integ = con.execute("pragma integrity_check").fetchone()[0]
    finally:
        con.close()
    if integ != "ok":
        print(f"kanban backup FAILED: integrity_check={integ} for {out}")
        return 1

    # Keep the newest KEEP snapshots (sorted by name == chronological).
    existing = sorted(glob.glob(os.path.join(DEST, "genelife-*.db")))
    for old in existing[:-KEEP]:
        os.remove(old)

    after = task_ids(out)
    vanished = {tid: meta for tid, meta in before.items() if tid not in after}

    size_kb = os.path.getsize(out) // 1024
    print(
        f"kanban backup ok: {os.path.basename(out)} — {tasks} tasks, {comments} comments, "
        f"{size_kb} KB, integrity ok; {len(existing[-KEEP:])} snapshot(s) kept"
        + ("" if before else " (first run: no deletion baseline yet)")
    )
    if vanished:
        print(f"deleted task(s) since {os.path.basename(prior[-1])} — investigate: "
              f"nothing but an operator may run `hermes kanban rm`:")
        for tid, meta in sorted(vanished.items()):
            print(f"  deleted task {tid} | {meta}")
    return 0


if __name__ == "__main__":
    sys.exit(main())
