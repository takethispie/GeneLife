#!/usr/bin/env python3
"""Open the pull request for a kanban card, from the CARD itself.

Why this exists: the lander links a `done` card to its PR, and for want of a structured
link it used to guess from prose ("PR #84", "(t_xxxx)" in a title, a body mention). Both
repos number their PRs from 1, so a prose number is ambiguous across repos, and the guesses
mis-attributed PRs to unrelated cards. This helper removes the guessing: the PR is created
from the card, so the title, the body and the branch always agree with it.

Usage:
    scripts/card-pr.py <card-id> [--base develop] [--body-file notes.md] [--dry-run]

It refuses (exit 1) unless:
  * the current branch is named `<type>/<handle>/<slug>` (the board convention), and
  * that branch matches the card's recorded `branch_name` (when the card has one), and
  * the PR title would carry the card id.
"""
from __future__ import annotations

import argparse
import json
import re
import subprocess
import sys

BRANCH_RE = re.compile(r"^(feat|fix|test|docs|chore|perf|refactor)/[A-Za-z0-9._-]+/[A-Za-z0-9._-]+$")
CARD_RE = re.compile(r"^t_[0-9a-f]{8}$")


def run(argv: list[str], check: bool = True) -> subprocess.CompletedProcess:
    return subprocess.run(argv, capture_output=True, text=True, check=False if not check else True)


def out(argv: list[str]) -> str:
    return run(argv).stdout.strip()


def fail(msg: str) -> "NoReturn":
    print(f"card-pr: {msg}", file=sys.stderr)
    raise SystemExit(1)


def card(card_id: str) -> dict:
    raw = out(["hermes", "kanban", "show", card_id, "--json"])
    start = raw.find("{")
    if start < 0:
        fail(f"cannot read card {card_id} (no JSON from `hermes kanban show`)")
    return json.loads(raw[start:]).get("task") or {}


def main() -> int:
    ap = argparse.ArgumentParser(description="Open the PR for a kanban card, from the card.")
    ap.add_argument("card_id")
    ap.add_argument("--base", default="develop", help="base branch (develop only - master is human-merge)")
    ap.add_argument("--body-file", default=None, help="extra markdown appended to the PR body")
    ap.add_argument("--draft", action="store_true")
    ap.add_argument("--dry-run", action="store_true")
    args = ap.parse_args()

    if not CARD_RE.match(args.card_id):
        fail(f"'{args.card_id}' is not a card id (t_ + 8 hex)")

    info = card(args.card_id)
    title = (info.get("title") or "").strip()
    branch_field = (info.get("branch_name") or "").strip()
    head = out(["git", "rev-parse", "--abbrev-ref", "HEAD"])

    if not BRANCH_RE.match(head):
        fail(f"current branch '{head}' is not <type>/<handle>/<slug> "
             f"(type in feat|fix|test|docs|chore|perf|refactor) - rename before opening a PR")
    if branch_field and branch_field != head:
        fail(f"card {args.card_id} records branch_name '{branch_field}' but HEAD is '{head}' - "
             f"refusing to attach a PR on a different branch")

    pr_title = f"({args.card_id}) {title}".strip()
    body = [f"Card: {args.card_id}", "", f"Branch: `{head}`", f"Base: `{args.base}`"]
    if args.body_file:
        with open(args.body_file, encoding="utf-8") as fh:
            body += ["", fh.read().strip()]

    cmd = ["gh", "pr", "create", "--base", args.base, "--head", head,
           "--title", pr_title, "--body", "\n".join(body)]
    if args.draft:
        cmd.append("--draft")
    print("card-pr:", " ".join(cmd))
    if args.dry_run:
        return 0
    proc = subprocess.run(cmd, capture_output=True, text=True)
    if proc.returncode != 0:
        fail(f"gh pr create failed: {(proc.stderr or proc.stdout).strip()[:400]}")
    print(proc.stdout.strip())
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
