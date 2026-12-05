# Decision — a player may read any genos's household

- **Date:** 2026-12-05
- **Owner ruling:** *"reverse that, you should show all the details as for the genos you control"* —
  said about the HUD, which answered `refused - not permitted` for a genos the player does not
  control.
- **Supersedes:** `D-V8-2` (`docs/plans/ROADMAP.md` §2), for the household read only.
- **Scope:** server, one route. The client half is Godot UI Dev's.

## What D-V8-2 said

> A player may read their own genos' household and causes, including the household members' names
> and cause lines; a player may not read another household's.

It was implemented as a player-policy path — `GET /api/family/genoses/{id}/household` behind
`AuthPolicies.Player` — and enforced by `PlayerHouseholdPolicy.Decide`, which compared the caller's
own genos with the requested id and answered `403 {"error":"forbidden"}` for anything else. The
refusal was deliberate and documented: a 404 would let a caller probe which households exist.

## The decision

**The household read serves the genos the route names, whoever controls it.** Same URL, same
response shape, no new endpoint. A caller's identity is not consulted; there is no ownership rule
left on this path.

- `GET /api/family/genoses/{genosNetworkId}/household` stays `[Authorize(Policy =
  AuthPolicies.Player)]`. It is a player read, and the admin surface is not widened or reused: every
  route in `FamilyEndpoints` remains `AuthPolicies.Admin` and is untouched.
- The response is `SimulationEngine.BuildPlayerHousehold(genosNetworkId)` unchanged: the household's
  id, its unit and property, the tick, and one entry per living member with network id, name, role
  and that member's cause lines.
- A genos that does not exist, or that belongs to no household, is `404 {"message": "That genos does
  not belong to a household."}` — a fact about the world, not a refusal about the caller. The path
  answers no `403`.
- `PlayerHouseholdPolicy` is **deleted**, with its unit tests. Inverted it would allow every id for
  every caller — a rule with no content — and "not-owner" was its only rule. What remains is the
  lookup `BuildPlayerHousehold` already performs and reports as `null`; a policy that restated it
  would be a rule nobody calls. The reversal is pinned at the edge instead, in
  `PlayerFamilyEndpointTests`: another player's genos is served (or reported missing), never refused
  as not-yours, and a missing genos is a 404.

## Why the owner reversed it

The genos sheet and the HUD are the window on the town: a player looking at a genos they do not
control was shown `refused - not permitted` where the household should be, which reads as a broken
panel rather than as a boundary. The owner's ruling is that the details should be shown "as for the
genos you control" — one household rendering, not two.

## The cost, stated plainly

What D-V8-2 protected was **another household's causes and names**. Any authenticated player can now
read them, for any genos id, without controlling it: who lives with whom, each member's name, role,
and each cause line. That is the price of the ruling, and it is accepted rather than mitigated — no
redaction, no partial household, no "own only" fallback.

The route is still gated on being a player: an unauthenticated caller gets `401`, and no admin
policy was relaxed to get here. The `/api/causes/me` route is unchanged and still reads the caller's
own genos; what changes is that cause lines arrive with any household that is read.

## What this decision does not change

`GET /api/family/genoses/{genosId}`, every admin route, the client, the simulation, the schema and
the household model. Nothing about ownership, control or the household composition itself moves;
only who may read it.

## Links

- `docs/plans/ROADMAP.md` §2 — the `D-V8-2` line, updated to record this reversal.
- `Genelife.API/Endpoints/Wolverine/PlayerFamilyEndpoints.cs` — the route.
- `Genelife.Application/Services/SimulationEngine.cs` `BuildPlayerHousehold` — the read itself.
