using Genelife.Api.Services;
using Genelife.Application.Systems;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Components.Life;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Housing;
using Genelife.Life;
using Genelife.Values;
using Arch.Core;
using Arch.Core.Extensions;

namespace Genelife.UnitTests.LifeStages;

/// <summary>
/// Population-continuity backstop (GDD §4.5/§4.6). Immigration must not stay
/// paused while the town dies out, and a long run must never reach extinction
/// silently.
/// </summary>
public class PopulationContinuityTests
{
    // ----- Part 1: the continuity floor on ImmigrationPolicy -----

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Continuity_floor_defaults_clearly_below_the_seeded_target()
    {
        var policy = new ImmigrationPolicy { TargetPopulation = 5000 };

        // Default is a share of the seeded target, so it is always clearly
        // below it — a backstop, never a target band.
        Assert.Equal(1250, policy.EffectiveContinuityFloor());
        Assert.True(policy.EffectiveContinuityFloor() < policy.TargetPopulation);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Continuity_floor_is_configurable_and_can_be_disabled()
    {
        var policy = new ImmigrationPolicy { TargetPopulation = 5000 };

        policy.ContinuityFloor = 4000;
        Assert.Equal(4000, policy.EffectiveContinuityFloor());

        policy.ContinuityFloor = 0;
        policy.ContinuityFloorShare = 0m;
        Assert.Equal(0, policy.EffectiveContinuityFloor());
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Immigration_stays_paused_above_the_floor_when_unemployment_is_high()
    {
        var (world, economy) = BuildTownOfJobSeekers(seekers: 5);
        economy.Life.Immigration.TargetPopulation = 1000;
        economy.Life.Immigration.AnnualArrivalShare = 0.5m;
        economy.Life.ImmigrationState.ArrivalBudget = 10;
        economy.Life.Immigration.ContinuityFloor = 2; // population (5) is above the floor

        HousingBootstrap.CreateStock(world, economy, economy.Clock.TicksPerMonth);

        var tick = (long)economy.Clock.TicksPerMonth;
        new PopulationInflowSystem(world, economy).Update(tick, economy.Clock);

        Assert.True(economy.Life.ImmigrationState.Paused);
        Assert.Equal(5, economy.Life.Index.TotalLiving); // no arrivals while paused
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Immigration_resumes_below_the_floor_despite_the_unemployment_pause()
    {
        var (world, economy) = BuildTownOfJobSeekers(seekers: 5);
        economy.Life.Immigration.TargetPopulation = 1000;
        economy.Life.Immigration.AnnualArrivalShare = 0.5m;
        economy.Life.ImmigrationState.ArrivalBudget = 10;

        HousingBootstrap.CreateStock(world, economy, economy.Clock.TicksPerMonth);
        var inflow = new PopulationInflowSystem(world, economy);
        var tick = (long)economy.Clock.TicksPerMonth;

        // Above the floor the labour-market pause holds.
        economy.Life.Immigration.ContinuityFloor = 2;
        inflow.Update(tick, economy.Clock);
        Assert.True(economy.Life.ImmigrationState.Paused);

        // Below the floor the backstop lifts the pause and admits arrivals.
        economy.Life.Immigration.ContinuityFloor = 10; // population (5) < floor (10)
        tick += economy.Clock.TicksPerMonth;
        inflow.Update(tick, economy.Clock);

        Assert.False(economy.Life.ImmigrationState.Paused);
        Assert.True(economy.Life.Index.TotalLiving > 5,
            $"expected arrivals below the floor, got {economy.Life.Index.TotalLiving}");
    }

    // ----- Part 2: the extinction guardrail -----

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Guardrail_fails_loudly_when_a_run_reaches_extinction()
    {
        // The measured die-off trajectory (card t_a8ceb6ea) continued to zero.
        var extincting = new[] { 5000, 4854, 3119, 1833, 983, 445, 255, 0 };

        var error = Assert.Throws<InvalidOperationException>(() =>
            ExtinctionGuardrail.AssertPersists("deliberately-extincting", extincting));

        Assert.Contains("reached extinction", error.Message);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Guardrail_passes_when_the_run_persists()
    {
        var persists = new[] { 5000, 4854, 3119, 1833, 983, 445, 255, 159 };

        var min = ExtinctionGuardrail.AssertPersists("healthy", persists);

        Assert.Equal(159, min);
    }

    private static (World World, EconomyContext Economy) BuildTownOfJobSeekers(int seekers)
    {
        var world = World.Create();
        var economy = new EconomyContext(world);
        economy.Life.AttachNetworkIdAllocator(entity => new NetworkId((ulong)entity.Id));

        for (var i = 0; i < seekers; i++)
        {
            var lifecycle = LifecycleFactory.Create(30, 0, economy.Clock, economy.Life.Policy);
            lifecycle.AgeTicks = 30L * economy.Clock.TicksPerYear;
            lifecycle.Stage = LifeStage.Work;

            var genos = world.Create(
                new GenName($"Seeker {i}"),
                new Needs(),
                new CurrentAction(ActionType.Idle, 0f),
                new Alive(30),
                new Location(0f, 0f),
                new Wallet(Money.FromUnits(100m)),
                new ConsumptionState(),
                new SkillProfile(),
                new Health(HealthSystem.InitialForAge(30)),
                lifecycle,
                new JobSeeker(true, Skill.None, Money.FromUnits(100m)));

            economy.Life.Index.OnBorn(LifeStage.Work);
            _ = genos;
        }

        return (world, economy);
    }
}
