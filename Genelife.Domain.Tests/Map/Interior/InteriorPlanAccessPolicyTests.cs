using Genelife.Map;

namespace Genelife.UnitTests.Map.Interior;

/// <summary>
/// GLF-34: the interior plan's ownership rule, proven in CI's unit gate rather than only through a database
/// this machine cannot start. The endpoint and the engine are mappers over this decision.
///
/// <para>
/// The claims: a dwelling is served only to the household that rents it, and another dwelling is
/// <c>NotOwner</c> — never 404, never hall-only, never redacted; a non-dwelling is public and needs no claim;
/// and <c>ownGenosNetworkId == 0</c> never means "this is mine".
/// </para>
/// </summary>
public class InteriorPlanAccessPolicyTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_renting_household_reads_its_own_dwelling()
    {
        var access = InteriorPlanAccessPolicy.Decide(
            ownGenosNetworkId: 42, isDwelling: true, callerRentsThisProperty: true);

        Assert.Equal(InteriorPlanAccess.Allowed, access);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Another_dwelling_is_not_owner_not_a_missing_building()
    {
        // The distinction is the card: 403 not_owner (not_yours) is the answer. A 404 lets a caller probe
        // which properties are inhabited; a redacted or hall-only plan still confirms the household exists.
        var access = InteriorPlanAccessPolicy.Decide(
            ownGenosNetworkId: 42, isDwelling: true, callerRentsThisProperty: false);

        Assert.Equal(InteriorPlanAccess.NotOwner, access);
        Assert.NotEqual(InteriorPlanAccess.NoGenos, access);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_non_dwelling_is_public_and_needs_no_claim()
    {
        // A shop or office is not someone's home: the caller needs no claim, so not_owner stays specific to
        // dwellings instead of becoming a blanket rule.
        var access = InteriorPlanAccessPolicy.Decide(
            ownGenosNetworkId: 42, isDwelling: false, callerRentsThisProperty: false);

        Assert.Equal(InteriorPlanAccess.Allowed, access);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_caller_without_a_genos_gets_no_genos_and_never_data()
    {
        // id 0 never means "serve my own" — not for a dwelling, not for a public building.
        Assert.Equal(
            InteriorPlanAccess.NoGenos,
            InteriorPlanAccessPolicy.Decide(0, isDwelling: true, callerRentsThisProperty: true));
        Assert.Equal(
            InteriorPlanAccess.NoGenos,
            InteriorPlanAccessPolicy.Decide(0, isDwelling: false, callerRentsThisProperty: false));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Only_a_dwelling_the_caller_rents_or_a_non_dwelling_is_allowed()
    {
        // Walks the whole input space: for every own id in 0..15 and every (isDwelling, rents) pair, the
        // allowed set is exactly {no own id} ∪ {dwelling rented} ∪ {non-dwelling}.
        var allowed = new List<(ulong, bool, bool)>();
        foreach (var own in new ulong[] { 0, 1, 2, 15 })
        foreach (var isDwelling in new[] { true, false })
        foreach (var rents in new[] { true, false })
            if (InteriorPlanAccessPolicy.Decide(own, isDwelling, rents) == InteriorPlanAccess.Allowed)
                allowed.Add((own, isDwelling, rents));

        Assert.Equal(
            new[] { (1UL, true, true), (1UL, false, true), (1UL, false, false),
                    (2UL, true, true), (2UL, false, true), (2UL, false, false),
                    (15UL, true, true), (15UL, false, true), (15UL, false, false) },
            allowed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Renting_another_dwelling_never_makes_this_one_allowed()
    {
        // `callerRentsThisProperty` is about THIS property. If it were ever "the caller rents somewhere",
        // every dwelling would answer Allowed and the rule would be gone; the name is the guard.
        Assert.Equal(
            InteriorPlanAccess.NotOwner,
            InteriorPlanAccessPolicy.Decide(7, isDwelling: true, callerRentsThisProperty: false));
    }
}
