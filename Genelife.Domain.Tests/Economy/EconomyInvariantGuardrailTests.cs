using Arch.Core;
using Genelife.Application.Systems;
using Genelife.Components.Gen;
using Genelife.Enums;

namespace Genelife.UnitTests.Economy;

/// <summary>
/// PR-time guardrails for the economy invariants that were previously only
/// <em>reported</em> (nightly performance job) or spot-checked. These run in the
/// fast tier on every push and cost no wall-clock, so a regression fails loudly
/// at PR time instead of surfacing days later.
///
/// <b>Need restoration</b> — a need is brought to exactly 100 by the
/// action-completion branch. The in-flight trickle alone leaves it short for a
/// normal-length action (Eating from 5 gains only ~40 over its 5 s), so a
/// second writer that clobbers the action before it completes is what silently
/// starves a genos. Both directions are asserted here, on one hand-built genos.
///
/// <para>The money-conservation and balance-band guardrails that needed a generated world are not
/// unit tests and are not asserted in this project.</para>
/// </summary>
public class EconomyInvariantGuardrailTests
{
    private const float DeltaTime = 1f / 20f;

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void NeedReachesFull_OnlyWhenTheActionCompletes()
    {
        var world = World.Create();
        var genos = world.Create(
            new Needs { Hunger = 5f, Energy = 100f, Hygiene = 100f, Bladder = 100f },
            new CurrentAction(ActionType.Eating, 5f));
        var action = new ActionSystem(world);

        // In-flight: the trickle (8/s) must not be able to top hunger up to 100.
        ((ISimulationSystem)action).Update(new SimulationContext(1, DeltaTime));
        Assert.True(world.Get<Needs>(genos).Hunger < 100f,
            "the in-flight trickle restored hunger to full - a need must only reach 100 on completion");

        // Run to completion, then assert the full restore happened.
        for (var t = 0; t < 1_000 && world.Get<CurrentAction>(genos).Type != ActionType.Idle; t++)
            ((ISimulationSystem)action).Update(new SimulationContext(t + 2, DeltaTime));

        Assert.Equal(ActionType.Idle, world.Get<CurrentAction>(genos).Type);
        Assert.Equal(100f, world.Get<Needs>(genos).Hunger);
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(ActionType.Eating, 5f)]
    [InlineData(ActionType.Sleeping, 8f)]
    [InlineData(ActionType.Showering, 3f)]
    [InlineData(ActionType.UsingToilet, 2f)]
    public void CompletedAction_RestoresItsNeedToExactlyFull(ActionType action, float duration)
    {
        var world = World.Create();
        var genos = world.Create(
            new Needs { Hunger = 5f, Energy = 5f, Hygiene = 5f, Bladder = 5f },
            new CurrentAction(action, duration));
        var system = new ActionSystem(world);

        for (var t = 0; t < 2_000 && world.Get<CurrentAction>(genos).Type != ActionType.Idle; t++)
            ((ISimulationSystem)system).Update(new SimulationContext(t + 1, DeltaTime));

        Assert.Equal(ActionType.Idle, world.Get<CurrentAction>(genos).Type);
        var needs = world.Get<Needs>(genos);
        var restored = action switch
        {
            ActionType.Eating => needs.Hunger,
            ActionType.Sleeping => needs.Energy,
            ActionType.Showering => needs.Hygiene,
            ActionType.UsingToilet => needs.Bladder,
            _ => throw new ArgumentOutOfRangeException(nameof(action)),
        };
        Assert.Equal(100f, restored);
    }
}
