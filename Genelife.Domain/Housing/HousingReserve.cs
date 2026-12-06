using Arch.Core;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Values;

namespace Genelife.Housing;

/// <summary>
/// The <b>reserved pool</b> the PO ruled for GLF-86: a small, fixed number of homes and seats kept vacant
/// so that <i>the Kth player arrival on one world is granted a home</i> for K = 1..N.
///
/// <para><b>A runway is not a promise, and the measurement is why.</b> The seeded margin was
/// <see cref="HousingOptions.SeedVacancyRate"/> = 1.00 %, i.e. <c>ceil(1950 × 1.01) = 1970</c> units →
/// <b>exactly 20 spare</b>, and each arriving life permanently claimed one, so the margin died at arrival
/// #20 (GLF-92). Raising the percentage to 2 % only moves that wall from #20 to #40. So the pool here is
/// <b>N units</b> (<see cref="HousingOptions.PlayerArrivalReserveUnits"/>), marked with
/// <see cref="HeldForArrival"/>, which the simulation's own population never bids for.</para>
///
/// <para><b>Topped up as it is used.</b> When a player claims a held unit, the unit keeps its mark (it is
/// still the reserve's, see <see cref="HeldForArrival"/>) and <see cref="TopUp"/> marks one more vacant
/// unit so the pool is full again for the next arrival. When the player's household ends the unit falls
/// vacant and counts again by itself — nothing has to be returned, because nothing was ever given away.
/// The count is therefore of <b>vacant</b> marked units: an occupied marked unit is a claim in flight, not
/// a spare.</para>
///
/// <para><b>Deterministic.</b> Candidates are ordered by base rent, then by entity id — the same total order
/// <see cref="HousingAllocator.RankVacant"/> uses, with the id as the final tie-break so that two runs can
/// never disagree (the defect class GLF-96 is chasing).</para>
/// </summary>
public static class HousingReserve
{
    /// <summary>Marked units that are currently VACANT — the pool as it can be handed to an arrival.</summary>
    public static int Available(World world) => CountVacant(world);

    /// <summary>Every marked unit, vacant or not (an occupied one is a player's home in the reserve).</summary>
    public static int Marked(World world)
    {
        var marked = 0;
        world.Query(in new QueryDescription().WithAll<HeldForArrival>(), (ref HeldForArrival _) => marked++);
        return marked;
    }

    /// <summary>
    /// Bring the pool back to <see cref="HousingOptions.PlayerArrivalReserveUnits"/> vacant units, marking
    /// the cheapest qualifying ones. Returns how many units were newly marked.
    ///
    /// <para><b>Call it outside a query.</b> This adds components; see <see cref="HeldForArrival"/>.</para>
    ///
    /// <para><b>What qualifies:</b> a housing unit that is vacant, not condemned, not a shelter (a shelter
    /// is not the home the ruling promises), in a property that still exists, and above
    /// <see cref="HousingCostPolicy.UninhabitableThreshold"/>. If fewer units qualify than the target the
    /// pool is simply smaller than N — that is stated by <see cref="Available"/>, never fabricated by
    /// creating units.</para>
    /// </summary>
    public static int TopUp(World world, EconomyContext economy, long tick = 0)
    {
        var target = Target(economy.HousingOptions);
        if (target <= 0)
            return 0;

        var held = CountVacant(world);
        if (held >= target)
            return 0;

        var candidates = new List<(Entity Unit, Money BaseRent)>();
        world.Query(in new QueryDescription().WithAll<HousingUnit>(),
            (Entity unit, ref HousingUnit data) =>
            {
                if (!data.IsVacant || data.IsCondemned || data.Tier == HousingTier.Shelter)
                    return;
                if (world.Has<HeldForArrival>(unit))
                    return;                                  // already in the pool
                if (!world.IsAlive(data.Property) || !world.Has<Property>(data.Property))
                    return;
                if (data.Condition < HousingCostPolicy.UninhabitableThreshold)
                    return;
                candidates.Add((unit, data.BaseRent));
            });

        candidates.Sort((a, b) =>
        {
            var byRent = a.BaseRent.Cents.CompareTo(b.BaseRent.Cents);
            return byRent != 0 ? byRent : a.Unit.Id.CompareTo(b.Unit.Id);
        });

        var marked = 0;
        var markedIds = new List<ulong>(target);
        foreach (var candidate in candidates)
        {
            if (held + marked >= target)
                break;
            world.Add(candidate.Unit, new HeldForArrival());
            marked++;
            if (world.Has<NetworkId>(candidate.Unit))
                markedIds.Add(world.Get<NetworkId>(candidate.Unit).Value);
        }

        // P1e: the marker is a column on the unit's document, and this is the only thing that ever adds one —
        // so the pass states which units it marked. One fact for the pass, on the world stream: the units
        // belong to different properties and the mark itself lives on each unit.
        if (markedIds.Count > 0)
            economy.Emit(new Genelife.Messages.Events.UnitsHeldForArrival(markedIds, tick));

        return marked;
    }

    /// <summary>The pool's size for this world, from the policy (0 disables the reserve entirely).</summary>
    public static int Target(HousingOptions options) =>
        Math.Max(0, options.PlayerArrivalReserveUnits);

    private static int CountVacant(World world)
    {
        var vacant = 0;
        world.Query(in new QueryDescription().WithAll<HeldForArrival>(),
            (Entity unit, ref HeldForArrival _) =>
            {
                if (world.TryGet<HousingUnit>(unit, out var data) && data.IsVacant)
                    vacant++;
            });
        return vacant;
    }
}
