namespace Genelife.Family;

/// <summary>
/// What the player-policy household read answers for one request (D-V8-2, GLF-14).
/// </summary>
public enum PlayerHouseholdAccess
{
    /// <summary>The requested genos is the caller's own — the household may be served.</summary>
    Allowed = 1,

    /// <summary>The requested genos belongs to someone else — <c>403 not_owner</c> → not_yours.</summary>
    NotOwner = 2,

    /// <summary>The caller has no genos yet — <c>404 world_not_ready</c>.</summary>
    NoGenos = 3,

    /// <summary>The caller's own genos belongs to no household — <c>404 no_household</c>.</summary>
    NoHousehold = 4
}

/// <summary>
/// The one rule of the player-policy household read: a player may read their <b>own</b> genos' household
/// and no other (D-V8-2, GLF-14). The rule is a pure function so it is testable without a database, and so
/// the endpoint cannot grow a second opinion about it.
///
/// <para>
/// Another genos is <see cref="PlayerHouseholdAccess.NotOwner"/> — a refusal the client renders as
/// not_yours — never a silent 404. A 404 would read as "no such household" and let a caller probe for the
/// ones that exist; <c>not_owner</c> is the honest answer and carries no affordance.
/// </para>
/// </summary>
public static class PlayerHouseholdPolicy
{
    /// <summary>
    /// Decides the read. <paramref name="ownGenosNetworkId"/> is the caller's controlled genos (0 when
    /// there is none); <paramref name="requestedGenosNetworkId"/> is what the route was asked for.
    /// </summary>
    public static PlayerHouseholdAccess Decide(ulong ownGenosNetworkId, ulong requestedGenosNetworkId)
    {
        if (ownGenosNetworkId == 0)
            return PlayerHouseholdAccess.NoGenos;

        return requestedGenosNetworkId == ownGenosNetworkId
            ? PlayerHouseholdAccess.Allowed
            : PlayerHouseholdAccess.NotOwner;
    }
}
