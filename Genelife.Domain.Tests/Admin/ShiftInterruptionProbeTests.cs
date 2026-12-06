using System.Text;
using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Employment;

namespace Genelife.UnitTests.Admin;

/// <summary>
/// GLF-67 (a): <b>how much of the town's work is interrupted, and by what?</b> Pro-rata pay only helps if
/// interrupted shifts are common, and the reason matters: a need-driven interruption is the day finding its
/// limit, an action-driven one is a scheduling defect wearing an economy costume.
/// </summary>
public sealed class ShiftInterruptionProbeTests
{
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void Interrupted_shift_rate_and_cause()
    {
        var engine = new SimulationEngine { RandomSeed = 21 };
        engine.Initialize();
        engine.GeneratePopulation(200);
        var clock = engine.Economy!.Clock;

        var interrupted = new Dictionary<string, int>(StringComparer.Ordinal);
        var ticks = 3 * clock.TicksPerDay;
        for (var i = 0; i < ticks; i++)
        {
            engine.Tick(1f / 20f);
            foreach (var evt in engine.Economy.DrainEvents())
            {
                var name = evt.GetType().Name;
                if (name != "ShiftInterrupted")
                    continue;
                var cause = evt.GetType().GetProperty("Reason")?.GetValue(evt)?.ToString()
                            ?? evt.GetType().GetProperty("Need")?.GetValue(evt)?.ToString()
                            ?? "unknown";
                interrupted[cause] = interrupted.GetValueOrDefault(cause) + 1;
            }
        }

        var (completed, interruptedCount, expected) = engine.ExecuteWithWorld(world =>
        {
            var c = 0;
            var i2 = 0;
            var e = 0;
            world.Query(in new QueryDescription().WithAll<EmploymentRecord>(),
                (ref EmploymentRecord record) =>
                {
                    c += record.ShiftsCompleted;
                    i2 += record.Interruptions;
                    e += record.ShiftsExpected;
                });
            return (c, i2, e);
        });

        File.WriteAllText("/tmp/glf67-interruptions.txt", new StringBuilder()
            .AppendLine($"days={3} completed={completed} interrupted={interruptedCount} expected={expected}")
            .AppendLine("interruptions by cause (events over 3 days):")
            .Append(string.Join(Environment.NewLine, interrupted.OrderByDescending(kv => kv.Value)
                .Select(kv => $"  {kv.Key}: {kv.Value}")) + Environment.NewLine)
            .ToString());

        Assert.True(completed >= 0);
        engine.Shutdown();
    }
}
