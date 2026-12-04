namespace Genelife.Api.DTOs;

/// <summary>
/// The caller's own household, for the genos sheet (D-V8-2, GLF-14). Facts only — the client owns the
/// phrasing of every line (GDD ch.08 §8.5(2)).
///
/// <para>
/// This is the <b>player-policy</b> read: it names the household, the dwelling it occupies and every
/// member with their role and their cause lines. It is not the admin composition page
/// (<see cref="HouseholdCompositionStatus"/>) and does not replace it: a player reads exactly one
/// household — their own — and never another's. The admin routes stay admin-only.
/// </para>
/// </summary>
public sealed record PlayerHouseholdStatus(
    ulong HouseholdNetworkId,
    ulong? UnitNetworkId,
    ulong? PropertyNetworkId,
    long AsOfTick,
    IReadOnlyList<PlayerHouseholdMemberStatus> Members);

/// <summary>
/// One member of the caller's household: the name and role the sheet renders, plus that member's own
/// cause lines. <see cref="Causes"/> may be empty — a member with nothing to explain is a real state,
/// not a hole, and the client renders no lines rather than inventing one.
/// </summary>
public sealed record PlayerHouseholdMemberStatus(
    ulong GenosNetworkId,
    string Name,
    string Role,
    IReadOnlyList<CauseFact> Causes);
