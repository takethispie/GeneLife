#!/usr/bin/env python3
"""landed_apply.py: turn the lander's merge record into board state, on the board's side.

    python landed_apply.py [--apply] [--queue PATH] [--dry-run] [--json]

The seam
--------
`auto_lander.py` merges PRs from a cron child that must not mutate the board. So it writes
a line per merge to `landed-queue.jsonl` instead of a prose "Auto-landed: ..." note. This
script is what reads that file and moves the card `review -> done`, which is the ONLY order
the new state machine allows: done after the merge, never before.

It runs on its own cron tick (every 5m, `no_agent`), i.e. right after the lander that feeds
it. A line is applied at most once: applied lines are rewritten out of the queue and
appended to `landed-journal.jsonl`, so a crash mid-run re-applies nothing. The card is only
completed when it is still in `review` - a card someone already finished, reopened, or
blocked is reported, never overwritten.

Silent when there is nothing to apply: empty stdout is the steady state.
"""

from __future__ import annotations

import argparse
import json
import sys
from pathlib import Path

import board_link as bl

HERE = Path(__file__).resolve().parent
QUEUE = HERE / "landed-queue.jsonl"
JOURNAL = HERE / "landed-journal.jsonl"


def _read_queue(path: Path) -> list[dict]:
    if not path.exists():
        return []
    out: list[dict] = []
    for line in path.read_text(encoding="utf-8", errors="replace").splitlines():
        line = line.strip()
        if not line:
            continue
        try:
            entry = json.loads(line)
        except json.JSONDecodeError:
            continue
        if isinstance(entry, dict) and entry.get("task_id") and entry.get("pr_url"):
            out.append(entry)
    return out


def _write_queue(path: Path, entries: list[dict]) -> None:
    tmp = path.with_suffix(path.suffix + ".tmp")
    tmp.write_text("".join(json.dumps(e, sort_keys=True) + "\n" for e in entries), encoding="utf-8")
    tmp.replace(path)


def _journal(path: Path, entries: list[dict]) -> None:
    if not entries:
        return
    with path.open("a", encoding="utf-8") as fh:
        for entry in entries:
            fh.write(json.dumps(entry, sort_keys=True) + "\n")


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Apply landed PRs to their cards (review -> done).")
    ap.add_argument("--queue", default=str(QUEUE))
    ap.add_argument("--journal", default=str(JOURNAL))
    ap.add_argument("--apply", action="store_true",
                    help="no-op flag kept for symmetry: this script's only job IS the write")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--json", action="store_true")
    args = ap.parse_args(argv)

    queue_path = Path(args.queue)
    journal_path = Path(args.journal)
    entries = _read_queue(queue_path)
    if not entries:
        return 0

    applied: list[dict] = []
    dropped: list[dict] = []
    blocked: list[tuple[dict, str]] = []
    remaining: list[dict] = []

    for entry in entries:
        tid = str(entry["task_id"])
        url = str(entry["pr_url"])
        card = bl.read_card(tid)
        if card is None:
            dropped.append({**entry, "reason": "card no longer exists"})
            continue
        status = str(card.get("status") or "")
        if status == "done":
            applied.append({**entry, "applied": "already done"})  # idempotent re-run
            continue
        if status != "review":
            blocked.append(({**entry, "card_status": status},
                            f"card is '{status}', not 'review' - a merge applied to a card that "
                            f"had not been handed to review"))
            remaining.append(entry)
            continue
        if args.dry_run:
            applied.append({**entry, "applied": "would complete"})
            continue
        result = (f"Merged {url} ({entry.get('repo') or bl.repo_of(url)}, squash, branch deleted)"
                  if entry.get("number") not in (None, "")
                  else f"Merged {url}")
        summary = (f"Landed by auto-lander: PR merged at "
                   f"{entry.get('head_sha') or '(unrecorded)'} "
                   f"after {entry.get('checks') or 'check verification'}; card closed after the merge.")
        res = bl.kanban("complete", tid, "--result", result, "--summary", summary)
        if res.returncode != 0:
            err = (res.stderr or res.stdout or "").strip()[:300]
            attempts = int(entry.get("attempts") or 0) + 1
            blocked.append(({**entry, "attempts": attempts}, f"complete failed: {err}"))
            remaining.append({**entry, "attempts": attempts})
            continue
        applied.append({**entry, "applied": "completed"})

    if not args.dry_run:
        _write_queue(queue_path, remaining)
        _journal(journal_path, [e for e in applied if e.get("applied") == "completed"])
        _journal(journal_path, [{**e, "dropped": True} for e in dropped])

    lines: list[str] = []
    if applied:
        lines.append(f"landed-apply: {len(applied)} card(s) closed after merge:")
        lines.extend(f"  {e['task_id']}  {e['pr_url']}  ({e.get('applied')})" for e in applied)
    if blocked:
        lines.append(f"landed-apply: {len(blocked)} landed PR(s) could NOT be applied - the board "
                     f"does not match the merge:")
        for entry, note in blocked:
            lines.append(f"  {entry['task_id']}  {entry['pr_url']}\n    {note}")
    if dropped:
        lines.append(f"landed-apply: dropped {len(dropped)} queue line(s) for cards that no longer exist:")
        lines.extend(f"  {e['task_id']}  {e['pr_url']}" for e in dropped)

    if args.json:
        print(json.dumps({"applied": applied, "blocked": [
            {**e, "note": n} for e, n in blocked], "dropped": dropped}, indent=2))
    elif lines:
        print("\n".join(lines))
    return 0


if __name__ == "__main__":
    sys.exit(main())
