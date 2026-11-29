# Roadmap V7 — Candidate tracks

**Status:** tracks defined; Track 1 has delivered work and no track is released — see
[STATUS.md](STATUS.md), which is the authority on which rows are Done. Dates and the original
ranking below are kept as written. The three candidate tracks are ranked from
@main-dev's backend/infra input. Track 1 is the intended **spine**; tracks 2 and 3 are secondary.
Delivered state is recorded in [STATUS.md](STATUS.md); see [ROADMAPS.md](../ROADMAPS.md) for the series index.

**Scope:** server simulation, economy, persistence and the admin/operator plane. **Not a performance
roadmap** (see below).

**Builds on:** V1–V6 delivered state, the V5 balance bands, the V6 Release measurements, and
gabrielo's band guardrails (PR fast tier + perf tier).

---

## What V7 is NOT — performance

> **CORRECTION (2026-11-29, tech-leader).** This section used to end "another performance roadmap
> would be inventing work". The PO **reversed the performance freeze on 2026-11-28**, and the
> 32000x32000 world-scale work then refuted the reasoning this section rested on. The original
> claims are kept below with their errors marked, because the record of what was believed is worth
> more than a silently rewritten paragraph.

V6 left roughly **5× headroom**: the 2,000-genos gate runs p95 1.97 ms and the 5k synthetic fixture
10.8 ms, both against a 50 ms budget. Those measurements stand — **for the small worlds they were
taken on.**

- ~~Scale is not the binding constraint.~~ **Wrong at the product's default extent.** The default
  world is now 32000x32000, and at that extent three separate O(area) defects surfaced and were
  fixed: the pathfinder node-expansion cap (#138), the whole-map snapshot/broadcast at **128,975 ms
  and 4.69 GB per build** (#143), and `HousingMove`'s per-household candidate allocation (#142).
  Per-tick allocation was **142 MB**, not flat.
- Both perf opt-ins died on second contact (cadence staggering measured as noise in Release;
  parallel per-entity passes deleted for leaking foreground threads). **Still true — and not a
  licence to skip performance work.**
- **Performance work is in scope.** V6 is implemented and the 32000 work has landed: the loop holds
  20 Hz with a ~1.3 ms mean tick and zero dropped ticks under interactive use. Do not cite the old
  freeze.

---

## Track 1 — Economic closure and balance bands  *(spine)*

**Folder:** [`01-economic-closure/`](01-economic-closure/summary.md)

The largest documented debt, and it spans four roadmaps:

- **V1 open** — 1k–2k tuning of vacancy, company failures and wealth Gini.
- **V4 open** — `CohabitOnPairing` recalibration (30-year run: vacancy 17.7% → 26.6%, overcrowded
  units 3 → 9).
- **V5 open** — the 1k rent-burden miss. *State correction:* rent burden and Gini were brought back
  inside the bands by the rent-burden rebalance (`ede655b`, `HousingOptions.MaxRentIndex` 1.6 → 1.2);
  the regression that caused them bisected to `5ddc300`.
- Plus **61 health warnings** on the 2k ten-year run and **4 reproduction `Warn` levels** at 30 years.

**Deliverable — not building the gate; the gate already exists.** `AssertBalanceBands` covers rent burden,
Gini and the wage share of firm revenue at every scale, `AssertTargetBands` covers unemployment, homelessness,
pension funding and vacancy at 200, conservation is asserted at every scale, and gabrielo's guardrails now
hard-assert. The
open work is narrower: **three bands have no target at all** (company failure rate, health warnings,
reproduction warnings), **the record around the gate rots** (stale reds nobody catches), and **reconciling a
failure costs a bisect** (the message names neither the report file nor the aggregate). Plus the two carried
opt-ins ship or are deleted. Highest value because it unblocks features already built and not shipping.

## Track 2 — Operator plane completion

**Folder:** [`02-operator-plane/`](02-operator-plane/summary.md)

V6's own open item: the legacy admin endpoints block up to 50 ms waiting for the next tick — move
them to the `202 Accepted` + `/api/commands/{id}` pattern the newer endpoints already use. Pair it
with V2's deferred `RelocateBuildingCommand`. This is the difference between live ops that can be
interrupted and one that cannot, and the pattern already exists in-repo, so it is **mechanical rather
than inventive**.

## Track 3 — Persistence durability

**Folder:** [`03-persistence-durability/`](03-persistence-durability/summary.md)

V1→V5 took the schema from 4 → 15, and the V5 release checklist still contains a **manual**
migration/rollback rehearsal. Automate that rehearsal, and extend guard-style completeness checks to
the read models — the silent-stale-DTO bug (`CompaniesEqual`) was found by hand, and Marten
projections carry the same silent-staleness risk. V6 added no schema change, so V7 is the natural
place.

---

## Explicitly retired in V7

Every "still opt-in" marker must end V7 as either **shipped or deleted, with the reason recorded**:
`CohabitOnPairing` (V4/V5) and cadence staggering (V6 — decided: stays off). An opt-in that survives
two roadmaps is unpriced risk.

## Invariants V7 must not break

Per the cross-roadmap themes: **server authority** (the browser never mutates the world); **determinism**
(no `Random.Shared`, stable iteration order, replay tests); **money conservation** (integer-cent
`Money`, ledgered transfers); **collect → decide → apply**; **admin-first observability**; **schema
discipline**.
