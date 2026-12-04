namespace Genelife.Api.DTOs;

/// <summary>
/// One building's interior plan (ch.08 §8.5(3), track-05 spec §6). A <b>read model</b>: derived from
/// persisted facts, cached by <see cref="SpecHash"/>, never persisted itself and never carrying mutable
/// state — no rent, no arrears, no pantry, no tick, no occupancy counts.
///
/// <para>
/// <see cref="UnitNetworkId"/> is set for a dwelling and null otherwise: a dwelling's plan is the
/// <b>unit's</b>, never the block's footprint. <see cref="Occupancy"/> is null for a non-dwelling — there
/// is no field at all, not an empty list and not a zero.
/// </para>
/// </summary>
public sealed record InteriorPlanDto(
    ulong BuildingNetworkId,
    ulong? UnitNetworkId,
    string Kind,
    string SpecHash,
    int Revision,
    IReadOnlyList<InteriorRoomDto> Rooms,
    InteriorOccupancyDto? Occupancy);

/// <summary>One room: a closed <c>roomType</c>, a stable <c>roomId</c> and its order in the programme.</summary>
public sealed record InteriorRoomDto(
    string RoomId,
    string RoomType,
    int Order,
    IReadOnlyList<InteriorObjectDto> Objects);

/// <summary>
/// One object bound to a room. <see cref="Affordances"/> <b>may be empty</b>: that means geometry — drawn
/// with no tag — and it is a fact, not a hole. An object with no evaluable affordance is still published as
/// geometry; an affordance the server cannot evaluate is never invented to fill the list.
/// </summary>
public sealed record InteriorObjectDto(
    string ObjectId,
    string ObjectType,
    IReadOnlyList<InteriorAffordanceDto> Affordances);

/// <summary>
/// The binding the client would submit: an affordance id, the <see cref="PlayerActionKind"/> it commits
/// through, and its target. <see cref="ActionKind"/> null means "no wire action yet" — the object is inert
/// and the client shows no tag. Cost, duration and refusal <b>never</b> come from here; they come from
/// <c>POST /api/player/actions/catalogue</c>.
/// </summary>
public sealed record InteriorAffordanceDto(
    string AffordanceId,
    string? ActionKind,
    object? Target);

/// <summary>
/// Who is in the dwelling (track-05 spec §3). Three states, no fourth: <c>occupied</c> with the household's
/// members head-first, <c>vacant</c> with the literal line <c>no household — vacant</c>, and no
/// <see cref="InteriorPlanDto.Occupancy"/> field at all for a non-dwelling.
/// </summary>
public sealed record InteriorOccupancyDto(
    string State,
    IReadOnlyList<InteriorOccupantDto> Occupants);

/// <summary>One occupant: ids and facts, never prose and never a non-player resident in V1.</summary>
public sealed record InteriorOccupantDto(
    ulong GenosNetworkId,
    string Name,
    string Role);

/// <summary>The vocabulary the plan is allowed to name — the spec's nine and thirteen, closed.</summary>
public static class InteriorVocabulary
{
    public const string Occupied = "occupied";
    public const string Vacant = "vacant";
    public const string VacantLine = "no household — vacant";
}
