using Arch.Core;
using Genelife.Api.Services;
using Genelife.Application.Systems;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Components.Life;
using Genelife.Domain;
using Genelife.Economy;
using Genelife.Enums;

namespace Genelife.UnitTests.Systems;

/// <summary>
/// Regression for "the open action reports a zero-length span": a work shift is a timed action, so its
/// length must live on <see cref="CurrentAction.TimeRemaining"/> (the source of both the /api/data
/// countdown and the ledger's expected end) and the ledger must fill that end in when the duration
/// becomes known a tick after the span opened.
/// </summary>
public class WorkShiftDurationTests
{
    private const float DeltaTime = 1f / 20f;

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void ActionSystem_CountsAWorkShiftDownWithoutEverCompletingIt()
    {
        using var world = World.Create();
        var entity = world.Create(
            new Needs { Energy = 80f },
            new CurrentAction(ActionType.Working, 3.75f));
        var system = new ActionSystem(world);

        system.Update(1f);

        ref var action = ref world.Get<CurrentAction>(entity);
        Assert.Equal(ActionType.Working, action.Type);
        Assert.Equal(2.75f, action.TimeRemaining, 3);

        // Even past zero the shift stays an action: only WorkScheduleSystem ends a shift.
        system.Update(5f);

        ref var drained = ref world.Get<CurrentAction>(entity);
        Assert.Equal(ActionType.Working, drained.Type);
        Assert.Equal(0f, drained.TimeRemaining);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void WorkScheduleSystem_PutsTheShiftLengthOnTheCurrentAction()
    {
        using var world = World.Create();
        var economy = new EconomyContext(world);
        var genos = world.Create(
            new NetworkId(1),
            new Needs(),
            new CurrentAction(ActionType.Idle, 0f),
            new Lifecycle(LifeStage.Work, 0, 0),
            new Employee(Entity.Null, Entity.Null, "worker", 10m),
            new WorkSchedule(Entity.Null));
        var work = new WorkScheduleSystem(world, economy, interval: 1);

        var started = false;
        for (var tick = 1; tick <= 200 && !started; tick++)
        {
            work.Update(tick);
            started = world.Get<CurrentAction>(genos).Type == ActionType.Working;
        }

        Assert.True(started);

        var action = world.Get<CurrentAction>(genos);
        Assert.Equal(3.75f, action.TimeRemaining, 3);
        Assert.Equal(75, (int)Math.Round(action.TimeRemaining * economy.Clock.TicksPerSecond));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void TheOpenWorkSpan_IsAsWideAsTheClosedSpans_NotAZeroLengthSliver()
    {
        using var world = World.Create();
        var economy = new EconomyContext(world);
        var genos = world.Create(
            new NetworkId(1),
            new Needs(),
            new CurrentAction(ActionType.Idle, 0f),
            new Lifecycle(LifeStage.Work, 0, 0),
            new Employee(Entity.Null, Entity.Null, "worker", 10m),
            new WorkSchedule(Entity.Null));

        var store = new GenosActionLedgerStore();
        var ledgerSystem = new ActionLedgerSystem(world, store);
        var work = new WorkScheduleSystem(world, economy, interval: 1);

        long? openWidth = null;

        // Real tick order: the ledger observes at 250, the shift system writes at 330.
        for (var tick = 1; tick <= 400; tick++)
        {
            var context = new SimulationContext(tick, DeltaTime);
            ((ISimulationSystem)ledgerSystem).Update(in context);
            work.Update(tick);

            if (store.TryGet(1, out var ledger) && ledger.HasOpen && ledger.OpenAction == "work")
                openWidth = ledger.OpenExpectedEndTick - ledger.OpenStartTick;
        }

        var workSpans = store.For(1).Closed.Where(entry => entry.ActionType == "work").ToList();

        // Closed-spans cadence: 75 ticks of work. The in-flight block must promise that same width
        // from its first visible tick, not sit at zero until it ends.
        Assert.NotEmpty(workSpans);
        Assert.All(workSpans, span => Assert.Equal(75, span.EndTick - span.StartTick));
        Assert.Equal(75, openWidth);
    }
}
