# Decision — a player may read any genos's published detail

- **Date:** 2026-12-05
- **Owner ruling:** *"reverse that, you should show all the details as for the genos you control"* —
  said about the HUD, which answered `refused - not permitted` for a genos the player does not
  control.
- **Supersedes:** `D-V8-2` (`docs/plans/ROADMAP.md` §2).
- **Scope:** server, three routes. The client half is Godot UI Dev's.

## What D-V8-2 said

> A player may read their own genos' household and causes, including the household members' names
> and cause lines; a player may not read another household's.

It was implemented as a player-policy path — a small set of player reads separate from the operator
surface — and enforced by `PlayerHouseholdPolicy.Decide`, which compared the caller's own genos with
the requested id and answered `403 {"error":"forbidden"}` for anything else. The refusal was
deliberate and documented: a 404 would let a caller probe which households exist.

## The decision

**A player may read any genos's published detail, whoever controls it.** The route names the genos
that is served; the caller's identity is not consulted. Same URLs, same response shapes, no new
endpoints.

| route | what it serves | on a genos that does not exist |
|---|---|---|
| `GET /api/family/genoses/{genosNetworkId}/household` | household id, unit, property, tick, and each living member's network id, name, role and cause lines | `404 {"message":"That genos does not belong to a household."}` |
| `GET /api/causes/{genosNetworkId}` | the genos's structured cause facts (STATUS / CAUSES) | `404 {"message":"Genos not found"}` |
| `GET /api/family/genoses/{genosId}` | the one genos's published detail: traits, relationships, pregnancies, children, guardianships, household | `404 {"message":"Genos not found."}` |

**Each of these routes states `AuthPolicies.Player` on itself.** That is GLF-53's rule: a route says
whose audience it serves rather than inheriting one from its file or from the API-wide fallback. It
matters here because the audience of all three routes **changed from operator to player** —
`/api/causes/{genosNetworkId}` and `/api/family/genoses/{genosId}` were `AuthPolicies.Admin` until
this decision — and because the files they live in also hold operator routes that must not move.
`AuthPolicies.Player` admits both the `Player` and the `Admin` role, so the operator tools that
already call these routes keep working.

What stays as it was, deliberately:

- `GET /api/causes/me` — the self-scoped convenience that resolves the caller's own genos. It is not
  the general read and is not replaced by it.
- `GET /api/family/genoses` (the paged list) and `GET /api/family/traits` — operator surfaces, still
  `AuthPolicies.Admin`. They are lists over the whole town, not one genos's facts.
- Every other route in `FamilyEndpoints` and the rest of the admin API. Nothing here loosens an
  admin policy or reuses one.
- `GET /api/genoses/{id}` — it carries no `[Authorize]` and already worked; it is untouched.

## Why the owner reversed it

The genos sheet and the HUD are the window on the town: a player looking at a genos they do not
control was shown `refused - not permitted` where the household, the causes and the traits should
be, which reads as a broken panel rather than as a boundary. The owner's ruling is that the details
should be shown "as for the genos you control" — one genos sheet, not two.

## The cost, stated plainly

What D-V8-2 protected was **another household's causes and names** — and, with these two routes, a
stranger's traits, relationships, pregnancies, children and guardianships. Any authenticated player
can now read all of it, for any genos id, without controlling it. That is the price of the ruling,
and it is accepted rather than mitigated — no redaction, no partial payload, no "own only" fallback.

The routes are still gated on being a player: an unauthenticated caller gets `401`, and no admin
policy was relaxed to get here. What is gone is the ownership check, not the authentication.

## What this decision does not change

The client, the simulation, the schema and the household model. Nothing about ownership, control or
the facts themselves moves; only who may read them. The operator surfaces listed above stay
operator-only.

## Links

- `docs/plans/ROADMAP.md` §2 — the `D-V8-2` line, updated to record this reversal.
- `Genelife.API/Endpoints/Wolverine/PlayerFamilyEndpoints.cs` — the household route.
- `Genelife.API/Endpoints/Wolverine/CauseEndpoints.cs` — the causes route.
- `Genelife.API/Endpoints/Wolverine/FamilyEndpoints.cs` — the one genos's detail route.
- `Genelife.Application/Services/SimulationEngine.cs` — `BuildPlayerHousehold`, `BuildCauses`,
  `BuildFamilyGenos`.
