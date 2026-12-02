#!/usr/bin/env python3
"""Deploy the board automation from git into the Hermes profile that actually runs it.

Why this exists (card t_45d99d3f)
--------------------------------
The scripts that IMPLEMENT the team workflow - the auto-lander that merges, the queue applier
that closes cards, the PR helper that opens them, and the board library they share - used to
live ONLY in `~/AppData/Local/hermes/profiles/tech-leader/scripts/`. Git held none of them, so
the merge gate (a card needs `REVIEW-APPROVED <head>` before it lands) existed in exactly one
unversioned file: a profile rebuild, another machine or a careless `rm` silently reverted the
team to merging on green CI.

The source of truth is now `scripts/` in THIS repo, on `develop`. The profile keeps a copy
because cron runs files, not git - so the copy must be deployed, and drift must be visible.

Usage
-----
    python scripts/deploy_automation.py --check     # do the deployed copies match develop?
    python scripts/deploy_automation.py --deploy    # write develop's copies into the profile
    python scripts/deploy_automation.py --deploy --from HEAD   # deploy the working tree's commit

`--check` exits 1 on drift, so it can be a CI step or a pre-flight in a review. Nothing else in
this repo is deployed: only the four entry points (and their two test files) travel.

Note: the profile's state files (`auto_lander_state.json`, `landed-queue.jsonl`,
`landed-journal.jsonl`) are NOT touched - they live beside the deployed scripts and are the
lander's memory of what it already merged or reported.
"""
from __future__ import annotations

import argparse
import json
import os
import subprocess
import sys
from pathlib import Path

# Files that must exist in both places. Entry points first, then the library and the tests.
FILES = (
    "auto_lander.py",
    "landed_apply.py",
    "card_pr.py",
    "board_link.py",
    "auto_lander_selftest.py",
    "card_link_selftest.py",
)

DEFAULT_TARGET = Path(
    os.environ.get(
        "GENELIFE_AUTOMATION_DIR",
        Path(os.path.expanduser("~")) / "AppData/Local/hermes/profiles/tech-leader/scripts",
    )
)
REPO_ROOT = Path(__file__).resolve().parent.parent
STAMP = "automation-rev.json"


def git_show(rev: str, path: str) -> bytes | None:
    """The bytes of `path` at `rev`, or None when it does not exist there."""
    res = subprocess.run(
        ["git", "-C", str(REPO_ROOT), "show", f"{rev}:{path}"],
        capture_output=True,
    )
    return res.stdout if res.returncode == 0 else None


def head_commit(rev: str) -> str:
    res = subprocess.run(
        ["git", "-C", str(REPO_ROOT), "rev-parse", rev], capture_output=True, text=True
    )
    return res.stdout.strip() if res.returncode == 0 else "unknown"


def drift(rev: str, target: Path) -> list[tuple[str, str]]:
    """(file, why) for every file whose deployed copy is missing or stale."""
    out: list[tuple[str, str]] = []
    for name in FILES:
        source = git_show(rev, f"scripts/{name}")
        if source is None:
            out.append((name, f"not in {rev}"))
            continue
        deployed = target / name
        if not deployed.exists():
            out.append((name, "missing in the profile"))
        elif deployed.read_bytes() != source:
            out.append((name, f"differs from {rev}"))
    return out


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Deploy the kanban automation from git.")
    ap.add_argument("--deploy", action="store_true", help="write the files into the profile")
    ap.add_argument("--check", action="store_true", help="report drift; exit 1 when stale")
    ap.add_argument("--from", dest="rev", default="origin/develop",
                    help="git rev to deploy from (default: origin/develop)")
    ap.add_argument("--target", default=str(DEFAULT_TARGET), help="destination directory")
    args = ap.parse_args(argv)

    target = Path(args.target)
    if not args.deploy and not args.check:
        args.check = True  # the safe default: never write unless asked

    stale = drift(args.rev, target)
    commit = head_commit(args.rev)

    if args.check and not args.deploy:
        if not stale:
            print(f"automation: in sync with {args.rev} ({commit[:8]}) at {target}")
            return 0
        print(f"automation: {len(stale)} file(s) DRIFT from {args.rev} ({commit[:8]}):")
        for name, why in stale:
            print(f"  {name}: {why}")
        print("fix: python scripts/deploy_automation.py --deploy")
        return 1

    if not stale:
        print(f"automation: already in sync with {args.rev} ({commit[:8]}) - nothing written")
        return 0

    target.mkdir(parents=True, exist_ok=True)
    written: list[str] = []
    for name in FILES:
        source = git_show(args.rev, f"scripts/{name}")
        if source is None:
            print(f"  {name}: not in {args.rev}, SKIPPED", file=sys.stderr)
            continue
        (target / name).write_bytes(source)
        written.append(name)

    (target / STAMP).write_text(
        json.dumps({"source": args.rev, "commit": commit}, indent=1) + "\n", encoding="utf-8"
    )
    print(f"automation: deployed {len(written)} file(s) from {args.rev} ({commit[:8]}) to {target}")
    for name in written:
        print(f"  {name}")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
