using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Player;
using Genelife.Housing;

namespace Genelife.UnitTests.Player;

/// <summary>
/// GLF-86's acceptance, from the PO's ruling of 2026-12-06: <b>"the Kth player arrival on one world is
/// granted a home and a seat, for K = 1..N"</b> — a reserved pool, not a percentage.
///
/// <para><b>Why a percentage was rejected, as a measurement rather than an opinion.</b>
/// <see cref="HousingOptions.SeedVacancyRate"/> is 1.00 %, i.e. <c>ceil(1950 × 1.01) = 1970</c> units →
/// <b>exactly 20 spare</b>, and each arriving life permanently claimed one, so the margin was gone by
/// arrival #20 (GLF-92's `HousingCapacityProbeTests`). Doubling it only moves the wall to #40. A fixed
/// pool that is <i>topped up as it is used</i> is a promise instead of a runway.</para>
///
/// <para><b>What the two halves are.</b> Homes: units marked <see cref="HeldForArrival"/>, skipped by the
/// allocator paths the town's own population uses (moves, evictions, inflow). Seats: real
/// <see cref="OpenPosition"/> entities marked the same way, which the seed hire deliberately leaves unfilled
/// and the AI hiring pass skips — so <c>openings</c> keeps telling the truth in both directions.</para>
///
/// <para><b>Scope.</b> The scaffold world, like GLF-92's determinism gate, so this can live in the unit
/// gate and not only in a Scenario run.</para>
/// </summary>
public sealed class PlayerArrivalReserveTests
{
    /// <summary>
    /// The acceptance line itself: N lives in a row on ONE world, every one granted a home and a seat.
    /// The first arrival was never the hard case — the town is full by the twentieth (GLF-92) — so this
    /// asserts <b>every</b> K, not the first.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_Kth_arrival_is_granted_a_home_and_a_seat_for_every_K()
    {
        using var world = new World();
        var target = world.ReserveTarget;

        Assert.True(target > 0, "the reserve must be switched on for this test to mean anything");

        for (var k = 1; k <= target; k++)
        {
            var granted = world.Onboard($"reserve-player-{k}");

            // The defect this card closes, stated per arrival: a life with no household is the
            // `no_household` the gate saw (foodUnits=0, every home verb refusing at the grant).
            Assert.True(granted.Household != 0UL, $"arrival #{k} of {target} was granted no household");
            Assert.True(granted.Unit != 0UL, $"arrival #{k} of {target} was granted no unit");

            // And the seat: `no_openings` with 130 adverts was what a fresh life answered on the mature
            // default world (GLF-92's witness) — the life had a home and nowhere to work.
            Assert.True(granted.Office != 0UL, $"arrival #{k} of {target} was granted no seat");
            Assert.True(granted.Company != 0UL, $"arrival #{k} of {target} was hired by no company");
        }
    }

    /// <summary>
    /// "Topped up as it is used": claiming a reserved unit does not shrink the pool. Without the top-up the
    /// pool would be the very runway the ruling rejected, only counted in units instead of percent.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Claiming_the_pool_does_not_shrink_it()
    {
        using var world = new World();
        var target = world.ReserveTarget;

        Assert.Equal(target, world.VacantReserve());

        for (var k = 1; k <= target; k++)
        {
            world.Onboard($"topup-player-{k}");
            Assert.True(
                world.VacantReserve() >= target,
                $"after arrival #{k} the pool had {world.VacantReserve()} vacant units, target {target}");
        }
    }

    /// <summary>
    /// The reserve is reserved: the allocation path the town's own population uses cannot see a held unit,
    /// while the path enrolment uses can. One condition without the other would be a comment, not a rule —
    /// a filter that hides the unit from everybody would just be a smaller town.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_town_cannot_bid_for_a_reserved_unit_but_an_arrival_can()
    {
        using var world = new World();

        var (townSees, arrivalSees) = world.RankVacantCounts();
        Assert.True(arrivalSees > 0, "enrolment must be able to see the reserved units");
        Assert.Equal(arrivalSees - world.VacantReserve(), townSees);

        var (allSeats, simulationMayTake) = world.SeatCounts();
        Assert.True(allSeats > simulationMayTake,
            $"the world has {allSeats} open seats and the town's own hiring may take {simulationMayTake}: " +
            "the reserve exists but nothing is being held back from the population");
    }

    private sealed class World : IDisposable
    {
        private readonly SimulationEngine engine;

        public World()
        {
            engine = new SimulationEngine();
            engine.Initialize();
            engine.GeneratePopulation(20);
        }

        public int ReserveTarget => engine.Economy!.HousingOptions.PlayerArrivalReserveUnits;

        /// <summary>Units still in the pool: marked AND vacant.</summary>
        public int VacantReserve() => engine.ExecuteWithWorld(HousingReserve.Available);

        /// <summary>(what the town's allocator sees, what enrolment sees) — the two paths, one call apart.</summary>
        public (int Town, int Arrival) RankVacantCounts() => engine.ExecuteWithWorld(world =>
        {
            var allocator = new HousingAllocator(world, engine.Economy!);
            return (allocator.RankVacant(
                    PlayerOnboarding.StartingGrant, members: 1, includeShelter: false,
                    includeHeldForArrival: false).Count,
             allocator.RankVacant(
                    PlayerOnboarding.StartingGrant, members: 1, includeShelter: false,
                    includeHeldForArrival: true).Count);
        });

        /// <summary>(real open seats, seats the AI hiring pass may take).</summary>
        public (int All, int SimulationMayTake) SeatCounts() => engine.ExecuteWithWorld(world =>
        {
            var all = 0;
            var free = 0;
            world.Query(in new QueryDescription().WithAll<OpenPosition>(),
                (Arch.Core.Entity entity, ref OpenPosition _) =>
                {
                    all++;
                    if (!world.Has<Genelife.Components.Employment.HeldForArrival>(entity))
                        free++;
                });
            return (all, free);
        });

        public (ulong Unit, ulong Household, ulong Office, ulong Company) Onboard(string playerId)
        {
            var networkId = engine.EnsurePlayerGenos(playerId);
            return engine.ExecuteWithWorld(world =>
            {
                if (!engine.NetworkIds.TryGetEntity(new NetworkId(networkId), out var genos))
                    return (0UL, 0UL, 0UL, 0UL);

                var unit = 0UL;
                var household = 0UL;
                if (world.Has<PlayerHousing>(genos))
                {
                    var lease = world.Get<PlayerHousing>(genos);
                    unit = Id(lease.Unit);
                    household = Id(lease.Household);
                }

                var office = 0UL;
                var company = 0UL;
                if (world.Has<Employee>(genos))
                {
                    var employee = world.Get<Employee>(genos);
                    office = Id(employee.Office);
                    company = Id(employee.Company);
                }

                return (unit, household, office, company);

                ulong Id(Arch.Core.Entity entity) =>
                    engine.NetworkIds.TryGetNetworkId(entity, out var id) ? id.Value : 0UL;
            });
        }

        public void Dispose() => engine.Shutdown();
    }
}
