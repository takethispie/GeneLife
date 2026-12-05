---
name: markdown-ticketing
description: Use when filing or updating a GeneLife ticket in docs/tickets.
---

# Markdown ticketing

Tickets are plain markdown files under `docs/tickets/`, one file per unit of work, plus one index.
They exist so a piece of work has a stable name, a status and a PR number without a board.

## Layout

```
docs/tickets/
  status.md          the index — one line per ticket
  0001-<slug>.md     a ticket
  0002-<slug>.md
```

## The index (`docs/tickets/status.md`)

Exactly one line per ticket, in number order:

```
| Ticket | Status | PR |
|---|---|---|
| 0001-world-creation-perf | in-progress | #329 |
```

- The **Ticket** cell is the file's slug **without** the number (`world-creation-perf`).
- **Status** is one of `open`, `in-progress`, `blocked`, `done` — nothing else.
- **PR** is `#<number>` once one exists, `—` before that.
- The index is updated in the SAME commit that changes the ticket's status or opens its PR.

## A ticket file

- Name: `<NNNN>-<kebab-slug>.md`, four digits, dash, slug (`0007-chunk-cache-pack.md`).
- The number is **incremental and never reused**: take the highest number in `docs/tickets/` and add
  one. A deleted ticket's number stays retired; never renumber existing files.
- The first heading is the human title; the slug is a kebab-case version of it.

```markdown
# World creation is slow at 2 500 genoses

- **Status:** open
- **PR:** —

## Context

What is wrong or wanted, in one paragraph. State the symptom and where it comes from.

## Acceptance

What must be true when this is done, as observable statements.

## References

- `docs/research/initial-population-distribution.md`
- `docs/plans/company-revenue-visibility-plan.md`
```

## References: research and plans only — NEVER the roadmap

A ticket may cite files under `docs/research/` and `docs/plans/` (individual plan documents).
It must **not** reference the roadmap — not `docs/plans/ROADMAP.md`, and not any versioned or
release roadmap path (those were deleted; see the history note in `ROADMAP.md`). There is now
exactly one roadmap, and it is still not citable: roadmaps are direction, not work; a ticket
points at the evidence and the plan that justify it.

## Rules

- **Filing is not starting.** A ticket is a record of a unit of work, not a queue entry and not a
  commitment by anyone to do it: filing one, or a batch of them, starts nothing and assigns nothing.
  A filed ticket is `open`; it becomes `in-progress` only when someone is actually on it, and its
  `PR` cell stays `—` until an implementation PR exists. Work never begins from a ticket unless it
  has been asked for.
- **One ticket = one unit of work that can land as one PR.** If it needs two PRs, file two tickets.
- **Do not file a ticket for trivial work** (a typo, a one-line fix): the PR is the record.
- **A ticket is not a plan.** No multi-week schedules, no phases; the plan lives in `docs/plans/`.
- **Status follows reality**: `in-progress` when someone is on it, `blocked` only with the blocker
  named in the ticket body, `done` only when the PR is merged.
- **Never delete a ticket file**; mark it `done` (or close it in the body) so the number stays
  traceable.
