using System.Text;
using Arch.Core;
using Genelife.Api.Services;
using Genelife.Application.Systems;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Values;

namespace Genelife.UnitTests.Admin;

/// <summary>
/// GLF-67: is the V5 Gini a property of the world or of the instant it is sampled?
///
/// <para>The guardrail reads <c>MetricHistory[^1].Gini</c> once a year, computed over wallet + savings at that
/// tick. With rent posting daily, a wallet is drained and refilled every day, so the number depends on where
/// in the day the sample lands. This probe samples the same statistic many times inside a year and reports
/// its spread: if the spread straddles the 0.70 band, the band is measuring the sampling phase, not the town.
/// </para>
/// </summary>
public sealed class WealthGiniVarianceProbeTests
{
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void Year_end_gini_depends_on_the_instant_it_is_read()
    {
        var engine = new SimulationEngine { RandomSeed = 21 };
        engine.Initialize();
        engine.GeneratePopulation(200);
        var clock = engine.Economy!.Clock;

        var samples = new List<(long Tick, decimal Gini)>();
        var ticks = clock.TicksPerYear;
        var step = Math.Max(1, clock.TicksPerDay / 6);   // six samples per in-game day
        for (var i = 0; i < ticks; i++)
        {
            engine.Tick(1f / 20f);
            if (engine.CurrentTick % step != 0)
                continue;
            var gini = engine.ExecuteWithWorld(world =>
            {
                var wealth = new List<long>();
                world.Query(in new QueryDescription().WithAll<Alive>().WithNone<Genelife.Components.Gen.Dead>(),
                    (Entity entity, ref Alive _) =>
                    {
                        var cash = world.Has<Wallet>(entity) ? world.Get<Wallet>(entity).Balance : Money.Zero;
                        var savings = world.Has<SavingsAccount>(entity)
                            ? world.Get<SavingsAccount>(entity).Balance
                            : Money.Zero;
                        wealth.Add((cash + savings).Cents);
                    });
                return EconomyMetricsSystem.Gini(wealth);
            });
            samples.Add((engine.CurrentTick, gini));
        }

        var min = samples.MinBy(s => s.Gini);
        var max = samples.MaxBy(s => s.Gini);
        var avg = samples.Average(s => (double)s.Gini);
        File.WriteAllText("/tmp/glf67-gini-spread.txt", new StringBuilder()
            .AppendLine($"samples={samples.Count} over one in-game year (200 lives, seed 21)")
            .AppendLine($"min={min.Gini:F4} at tick {min.Tick}")
            .AppendLine($"max={max.Gini:F4} at tick {max.Tick}")
            .AppendLine($"mean={avg:F4}; V5 ceiling=0.70; outside band: {samples.Count(s => s.Gini > 0.70m)}/{samples.Count}")
            .ToString());

        Assert.True(samples.Count > 0);
        engine.Shutdown();
    }
}
