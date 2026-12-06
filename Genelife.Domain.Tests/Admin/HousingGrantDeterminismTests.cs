using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Player;

namespace Genelife.UnitTests.Admin;

/// <summary>
/// GLF-92's witness, and the reason the card outranks the other three: <b>the same input must give the
/// same answer.</b> The gate flipped row 4 (eat-at-home) between two runs of the same commits —
/// `leaseActive=true/foodUnits=6` on one world, `false/0` on the other — so a banner was a coin toss.
///
/// <para><b>What is asserted here, without a server:</b> two identical worlds onboard the same player to
/// the <i>same</i> home; a repeated grant on one world is idempotent; and a world whose spare housing is
/// exhausted refuses <i>every</i> extra life the same way — the same "no household" answer that made row 4
/// ABSENT. Together those say: the grant has no coin to toss; if two runs disagree, they are two different
/// worlds.</para>
///
/// <para>It is deliberately fast (the scaffold world) so it can run in the unit gate: the product-extent
/// measurement is <c>HousingCapacityProbeTests</c>.</para>
/// </summary>
public sealed class HousingGrantDeterminismTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Two_identical_worlds_grant_the_same_player_the_same_home()
    {
        using var first = new Fixture();
        using var second = new Fixture();

        var (firstUnit, firstHousehold) = first.Onboard("det-player");
        var (secondUnit, secondHousehold) = second.Onboard("det-player");

        Assert.NotEqual(0UL, firstUnit);
        Assert.Equal(firstUnit, secondUnit);
        Assert.Equal(firstHousehold, secondHousehold);
    }

    /// <summary>
    /// Candidate (b) from the card, made falsifiable: <b>the world must not still be settling when enrolment
    /// reads it.</b> One world is onboarded at once; an identical one is ticked first. If the grant reads
    /// state a landing pass has not finished writing, the two answers differ.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_grant_does_not_depend_on_how_long_the_world_has_been_settling()
    {
        using var immediate = new Fixture();
        using var settled = new Fixture();

        var atOnce = immediate.Onboard("det-player");
        for (var i = 0; i < 200; i++)
            settled.Tick();
        var later = settled.Onboard("det-player");

        Assert.NotEqual(0UL, atOnce.Unit);
        Assert.Equal(atOnce, later);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Onboarding_the_same_player_twice_is_idempotent()
    {
        using var world = new Fixture();

        var (firstUnit, firstHousehold) = world.Onboard("det-player");
        var vacantAfterFirst = world.VacantUnits();
        var (secondUnit, secondHousehold) = world.Onboard("det-player");

        Assert.Equal(firstUnit, secondUnit);
        Assert.Equal(firstHousehold, secondHousehold);
        Assert.Equal(vacantAfterFirst, world.VacantUnits());   // a second call must not claim a second unit
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_exhausted_world_refuses_every_life_the_same_way()
    {
        using var first = new Fixture();
        using var second = new Fixture();

        first.DrainSpare();
        second.DrainSpare();
        Assert.Equal(0, first.VacantUnits());
        Assert.Equal(0, second.VacantUnits());

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal((0UL, 0UL), first.Onboard($"late-{i}"));
            Assert.Equal((0UL, 0UL), second.Onboard($"late-{i}"));
        }
    }

    private sealed class Fixture : IDisposable
    {
        private const int ExtraLives = 30;

        private readonly SimulationEngine engine;
        private readonly HousingRegistry housing;

        public Fixture()
        {
            engine = new SimulationEngine();
            engine.Initialize();
            engine.GeneratePopulation(20);
            housing = engine.Economy!.Housing;
        }

        public int VacantUnits() => housing.VacantUnits().Count();

        /// <summary>Onboard one life and return (unit network id, household network id) — 0 when homeless.</summary>
        public (ulong Unit, ulong Household) Onboard(string playerId)
        {
            var networkId = engine.EnsurePlayerGenos(playerId);
            return engine.ExecuteWithWorld(world =>
            {
                Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(networkId), out var genos));
                if (!world.Has<PlayerHousing>(genos))
                    return (0UL, 0UL);
                var lease = world.Get<PlayerHousing>(genos);
                return (UnitId(lease.Unit), UnitId(lease.Household));

                ulong UnitId(Arch.Core.Entity entity) =>
                    engine.NetworkIds.TryGetNetworkId(entity, out var id) ? id.Value : 0UL;
            });
        }

        /// <summary>Spend the world's spare housing on lives, so the next arrival has nowhere to go.</summary>
        public void DrainSpare()
        {
            for (var i = 0; i < ExtraLives && VacantUnits() > 0; i++)
                engine.EnsurePlayerGenos($"filler-{i}");
        }

        public void Tick() => engine.Tick(1f / 20f);

        public void Dispose() => engine.Shutdown();
    }
}
