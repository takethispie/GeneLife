using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Employment;

namespace Genelife.UnitTests.Players;

/// <summary>
/// GLF-67: <b>the field that decides whether someone is paid twice must survive a save and a load.</b>
/// <see cref="WageDay.LastPaidDay"/> is the invariant "at most one wage per employee per in-game day", so a
/// restore that loses it can pay a second day's wage on the same day.
/// </summary>
public sealed class WageDayPersistenceTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_last_paid_day_survives_a_snapshot_and_a_restore()
    {
        using var engine = new SimulationEngine();
        engine.Initialize();
        engine.GeneratePopulation(20);

        var employee = Entity.Null;
        var paidDay = 7L;
        engine.ExecuteWithWorld(world =>
        {
            world.Query(in new QueryDescription().WithAll<Employee>(),
                (Entity entity, ref Employee _) => employee = entity);
            Assert.NotEqual(Entity.Null, employee);
            world.Add(employee, new WageDay { LastPaidDay = paidDay });
            return true;
        });

        var snapshot = engine.CaptureState(engine.NetworkIds);

        using var restored = new SimulationEngine();
        restored.Restore(snapshot, restored.NetworkIds);

        var restoredDay = restored.ExecuteWithWorld(world =>
        {
            world.Query(in new QueryDescription().WithAll<Employee>(),
                (Entity entity, ref Employee _) =>
                {
                    if (world.Has<WageDay>(entity))
                        employee = entity;
                });
            return world.Has<WageDay>(employee) ? world.Get<WageDay>(employee).LastPaidDay : -1L;
        });

        Assert.Equal(paidDay, restoredDay);
    }
}
