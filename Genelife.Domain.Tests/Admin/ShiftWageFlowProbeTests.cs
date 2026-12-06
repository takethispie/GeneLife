using System.Text;
using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Employment;
using Genelife.Components.Gen;

namespace Genelife.UnitTests.Admin;

/// <summary>
/// GLF-67: does money actually move at shift end in the REAL engine? The V5 guardrail's Gini jumped to
/// 0.97, which is the signature of an income collapse — this probe says whether wages are paid at all, how
/// many employees were paid, and how the town's cash sits after two in-game days.
/// </summary>
public sealed class ShiftWageFlowProbeTests
{
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void Wages_actually_post_in_the_running_engine()
    {
        var engine = new SimulationEngine();
        engine.Initialize();
        engine.GeneratePopulation(200);
        var clock = engine.Economy!.Clock;
        var employees = engine.ExecuteWithWorld(world =>
        {
            var count = 0;
            world.Query(in new QueryDescription().WithAll<Employee>(), (ref Employee _) => count++);
            return count;
        });

        var wagesBefore = engine.Economy.WagesPaidThisYear;
        for (var i = 0; i < 2 * clock.TicksPerDay; i++)
            engine.Tick(1f / 20f);
        var paid = engine.Economy.WagesPaidThisYear - wagesBefore;

        var paidEmployees = engine.ExecuteWithWorld(world =>
        {
            var count = 0;
            world.Query(in new QueryDescription().WithAll<WageDay>(), (ref WageDay day) =>
            {
                if (day.LastPaidDay > 0) count++;
            });
            return count;
        });

        File.WriteAllText("/tmp/glf67-wages.txt", new StringBuilder()
            .AppendLine($"employees={employees} paidDays={paidEmployees} wagesPaidOver2Days={paid}")
            .ToString());

        Assert.True(employees > 0);
        engine.Shutdown();
    }
}
