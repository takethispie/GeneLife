#!/usr/bin/env python3
"""card-pr.py: open a card's pull request, with the card<->PR link recorded as data.

    python card_pr.py <card-id> [--repo-dir .] [--repo OWNER/NAME] [--branch NAME]
                      [--base develop] [--push] [--no-review] [--dry-run] [--json]

What it does, in order
----------------------
1. Reads the card from the board.
2. Resolves the repo (--repo, else the card's workspace path, else the git remote of --repo-dir).
3. Resolves the branch: --branch, else the card's own branch_name (ignoring the dispatcher's
   `wt/<card>` placeholder, which is never a pushed branch), else the checked-out branch.
4. Proves the branch exists on origin (pushing it with --push if it does not).
5. Writes `branch_name` on the card - the structured link, created where it becomes TRUE.
6. Creates the PR with a `(<card-id>) <card title>` title and a `Card: <card-id>` body, or
   reuses the open PR that already exists for that branch (idempotent).
7. Moves the card to `review`, so the lander merges it and only THEN is it `done`.

Why a script and not a convention: every misattribution this board has had came from a
human (or a model) writing the link into prose by hand. Nobody types this one.
"""

from __future__ import annotations

import argparse
import json
import re
import sys

import board_link as bl


def _repo_from_git(repo_dir: str) -> str | None:
    res = bl.run(["git", "-C", repo_dir, "remote", "get-url", "origin"], timeout=30)
    if res.returncode != 0:
        return None
    m = re.search(r"[:/]([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+?)(?:\.git)?$", res.stdout.strip())
    return m.group(1) if m else None


def _current_branch(repo_dir: str) -> str | None:
    res = bl.run(["git", "-C", repo_dir, "rev-parse", "--abbrev-ref", "HEAD"], timeout=30)
    name = (res.stdout or "").strip()
    return name if res.returncode == 0 and name and name != "HEAD" else None


def _branch_on_origin(repo_dir: str, branch: str) -> bool:
    res = bl.run(["git", "-C", repo_dir, "ls-remote", "--heads", "origin", branch], timeout=90)
    return res.returncode == 0 and bool((res.stdout or "").strip())


def _push(repo_dir: str, branch: str) -> tuple[bool, str]:
    res = bl.run(["git", "-C", repo_dir, "push", "-u", "origin", branch], timeout=300)
    if res.returncode != 0:
        return False, (res.stderr or res.stdout or "").strip()[:300]
    return True, "pushed"


def main(argv: list[str] | None = None) -> int:
    ap = argparse.ArgumentParser(description="Open the PR for a Kanban card and record the link.")
    ap.add_argument("card_id")
    ap.add_argument("--repo-dir", default=".", help="checkout to read the branch from (default: .)")
    ap.add_argument("--repo", default=None, help="owner/name override")
    ap.add_argument("--branch", default=None, help="branch override")
    ap.add_argument("--base", default=bl.BASE_BRANCH)
    ap.add_argument("--push", action="store_true", help="push the branch if origin lacks it")
    ap.add_argument("--no-review", action="store_true", help="leave the card's status alone")
    ap.add_argument("--draft", action="store_true")
    ap.add_argument("--dry-run", action="store_true")
    ap.add_argument("--json", action="store_true")
    args = ap.parse_args(argv)

    out: dict = {"card": args.card_id, "ok": False}
    card = bl.read_card(args.card_id)
    if card is None:
        return bl.die(f"no such card: {args.card_id}")
    if card["status"] in ("done", "archived"):
        return bl.die(f"{args.card_id} is {card['status']}; a PR for finished work is not a new link")
    out["card_status"] = card["status"]
    out["card_title"] = card["title"]

    repo = (args.repo or bl.repo_for_path(card.get("workspace_path"))
            or _repo_from_git(args.repo_dir))
    if repo not in bl.REQUIRED_CHECKS:
        return bl.die(f"cannot place this card in a known repo (got {repo!r}); pass --repo")
    out["repo"] = repo

    stamped = str(card.get("branch_name") or "").strip()
    if bl.PLACEHOLDER_BRANCH_RE.match(stamped):
        stamped = ""  # dispatcher placeholder for a worktree card: not a pushed branch
    branch = (args.branch or stamped or _current_branch(args.repo_dir) or "").strip()
    if not branch:
        return bl.die("no branch: pass --branch, or run this from the card's checkout")
    if branch == args.base:
        return bl.die(f"refusing to open a PR from {args.base} onto itself")
    out["branch"] = branch

    if not _branch_on_origin(args.repo_dir, branch):
        if not args.push:
            return bl.die(f"branch '{branch}' is not on origin; re-run with --push to publish it")
        if args.dry_run:
            print(f"[dry-run] would push {branch} to {repo}", file=sys.stderr)
        else:
            ok, detail = _push(args.repo_dir, branch)
            if not ok:
                return bl.die(f"push failed: {detail}")

    if args.dry_run:
        _emit(out, args.json, f"[dry-run] would open a PR {repo} {branch} -> {args.base} "
                              f"titled '({args.card_id}) {card['title']}'")
        return 0

    changed = bl.stamp_branch(args.card_id, branch, source="card-pr")
    out["branch_recorded"] = changed

    gh = bl.gh_bin()
    ok, data = bl.gh_json(gh, ["pr", "list", "--repo", repo, "--head", branch, "--state", "open",
                               "--json", "url,number,title"])
    if not ok:
        return bl.die(f"gh pr list failed: {str(data)[:200]}")
    existing = data[0] if isinstance(data, list) and data else None
    if existing:
        pr_url = str(existing["url"] or f"https://github.com/{repo}/pull/{existing['number']}")
        out["pr_url"] = pr_url
        out["reused"] = True
    else:
        title = f"({args.card_id}) {card['title']}".strip()[:250]
        body = (f"Card: {args.card_id}\n\n"
                f"{card['title']}\n\n"
                f"Opened by `card-pr.py`. The card owns this PR by `branch_name` = `{branch}`; "
                f"prose in this body is never what links them.\n")
        cmd = [gh, "pr", "create", "--repo", repo, "--base", args.base,
               "--head", branch, "--title", title, "--body", body]
        if args.draft:
            cmd.append("--draft")
        res = bl.run(cmd, timeout=180)
        if res.returncode != 0:
            return bl.die(f"gh pr create failed: {(res.stderr or res.stdout or '').strip()[:400]}")
        m = bl.PR_URL_RE.search(res.stdout or "")
        if not m:
            return bl.die(f"gh pr create printed no PR URL: {(res.stdout or '').strip()[:200]}")
        pr_url = m.group(0)
        out["pr_url"] = pr_url
        out["reused"] = False

    if not args.no_review:
        note = f"PR open: {out['pr_url']} (branch `{branch}`, base `{args.base}`). Link is `branch_name`."
        res = bl.kanban("request-review", args.card_id, "--summary", note)
        out["moved_to_review"] = res.returncode == 0
        if res.returncode != 0:
            out["review_error"] = (res.stderr or res.stdout or "").strip()[:300]

    out["ok"] = True
    _emit(out, args.json,
          f"{out['pr_url']}  ({'reused existing' if out['reused'] else 'opened'}, "
          f"branch `{branch}`, base `{args.base}`)\\n"
          f"card {args.card_id}: "
          + ("moved to review - the lander merges it, then it is done"
             if out.get("moved_to_review")
             else f"status unchanged ({out.get('review_error') or '--no-review'})"))
    return 0


def _emit(out: dict, as_json: bool, text: str) -> None:
    print(json.dumps(out, indent=2) if as_json else text)


if __name__ == "__main__":
    sys.exit(main())
