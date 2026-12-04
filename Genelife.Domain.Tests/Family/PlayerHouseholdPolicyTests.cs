using Genelife.Family;

namespace Genelife.UnitTests.Family;

/// <summary>
/// D-V8-2 (GLF-14): a player may read their own genos' household and <b>not</b> another household's.
///
/// <para>
/// The rule is pure, so it is proven here without a database and without the wire — the HTTP test in
/// <c>PlayerFamilyEndpointTests</c> proves the route is wired to this decision, not that the decision is
/// right. A rule proven only through a database is a rule that cannot fail a merge in CI's unit gate.
/// </para>
/// </summary>
public class PlayerHouseholdPolicyTests
{
    [Fact]
    public void A_player_reads_their_own_household()
    {
        var access = PlayerHouseholdPolicy.Decide(ownGenosNetworkId: 42, requestedGenosNetworkId: 42);

        Assert.Equal(PlayerHouseholdAccess.Allowed, access);
    }

    [Fact]
    public void A_player_reading_another_genos_is_not_owner_not_a_missing_household()
    {
        // The distinction is the whole card: 403 not_owner (not_yours) is the answer, never 404. A 404
        // reads as "no such household" and lets the caller probe for the ones that exist.
        var access = PlayerHouseholdPolicy.Decide(ownGenosNetworkId: 42, requestedGenosNetworkId: 43);

        Assert.Equal(PlayerHouseholdAccess.NotOwner, access);
        Assert.NotEqual(PlayerHouseholdAccess.NoHousehold, access);
    }

    [Fact]
    public void Every_other_genos_id_is_not_owner()
    {
        // Not one sample: any id the caller does not control. 0 is included deliberately — a caller that
        // sends no genos id must not be treated as "no target, serve my own" by accident.
        foreach (var requested in new ulong[] { 0, 1, 41, 43, ulong.MaxValue })
            Assert.Equal(PlayerHouseholdAccess.NotOwner, PlayerHouseholdPolicy.Decide(42, requested));
    }

    [Fact]
    public void A_caller_without_a_genos_gets_no_genos_and_never_data()
    {
        Assert.Equal(PlayerHouseholdAccess.NoGenos, PlayerHouseholdPolicy.Decide(0, 0));
        Assert.Equal(PlayerHouseholdAccess.NoGenos, PlayerHouseholdPolicy.Decide(0, 42));
    }

    [Fact]
    public void Only_the_callers_own_genos_reaches_the_allowed_branch()
    {
        // Walks the whole id space a caller can send and asserts exactly one value is Allowed: the own one.
        // If a later change made a range or an "any id when none is given" allowed, this fails.
        var own = 7UL;
        var allowed = new List<ulong>();
        for (var requested = 0UL; requested < 64; requested++)
            if (PlayerHouseholdPolicy.Decide(own, requested) == PlayerHouseholdAccess.Allowed)
                allowed.Add(requested);

        Assert.Equal(new[] { own }, allowed);
    }
}
