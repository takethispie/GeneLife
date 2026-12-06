using System.Text;
using Arch.Core;
using Genelife.Api.Services;
using Genelife.Application.Systems;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Values;

namespace Genelife.UnitTests.Admin;

/// <summary>
/// GLF-67 diagnosis, not a guardrail: <b>what number did the guardrail compare, and is the window actually
/// populated in that seeded harness?</b> Reports the instant Gini, the windowed Gini, the sample count and the
/// snapshot history's last value side by side, in the guardrail's own setup (200 lives, seed 21, TestClock).
/// </summary>
public sealed class GiniWindowDiagnosisTests
{
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void What_the_guardrail_actually_compares()
    {
        var engine = new SimulationEngine();
        engine.ClockOptions = TestClock.Fast();
        engine.Initialize();
        engine.ExecuteWithWorld(world =>
        {
            var generator = new PopulationGenerator(
                world, engine.NetworkIds, engine.Economy!, engine.EmploymentIndex!,
                relationshipIndex: engine.Relationships,
                relationshipService: engine.RelationshipService!,
                relationshipOptions: engine.RelationshipOptions);
            generator.Generate(200, seed: 21);
            return 0;
        });

        for (var i = 0; i < 10 * engine.Economy!.Clock.TicksPerYear; i++)
            engine.Tick(1f / 20f);

        var windowSamples = engine.Economy.WealthWindow.Samples;
        var windowed = EconomyMetricsSystem.Gini(engine.Economy.WealthWindow.MeansInCents());
        var instant = engine.ExecuteWithWorld(world =>
        {
            var wealth = new List<long>();
            world.Query(in new QueryDescription().WithAll<Genelife.Components.Gen.Alive>()
                    .WithNone<Genelife.Components.Gen.Dead>(),
                (Entity entity, ref Genelife.Components.Gen.Alive _) =>
                {
                    var cash = world.Has<Wallet>(entity) ? world.Get<Wallet>(entity).Balance : Money.Zero;
                    var savings = world.Has<SavingsAccount>(entity)
                        ? world.Get<SavingsAccount>(entity).Balance
                        : Money.Zero;
                    wealth.Add((cash + savings).Cents);
                });
            return EconomyMetricsSystem.Gini(wealth);
        });
        var lastSnapshot = engine.Economy.MetricHistory.Count > 0 ? engine.Economy.MetricHistory[^1].Gini : -1m;

        var alive = engine.ExecuteWithWorld(world =>
        {
            var count = 0;
            world.Query(in new QueryDescription().WithAll<Genelife.Components.Gen.Alive>()
                    .WithNone<Genelife.Components.Gen.Dead>(),
                (Entity entity, ref Genelife.Components.Gen.Alive _) => count++);
            return count;
        });

        File.WriteAllText("/tmp/glf67-gini-diagnosis.txt", new StringBuilder()
            .AppendLine($"alive at end = {alive} (started 200)")
            .AppendLine("MetricHistory Gini per year: " + string.Join(", ",
                engine.Economy.MetricHistory.Select(snapshot => snapshot.Gini.ToString("F4"))))
            .AppendLine($"ticksPerDay={engine.Economy.Clock.TicksPerDay} ticksPerYear={engine.Economy.Clock.TicksPerYear}")
            .AppendLine($"window.Samples after 10 years (post-year-end reset) = {windowSamples}")
            .AppendLine($"windowed Gini now = {windowed:F4}")
            .AppendLine($"instantaneous Gini now = {instant:F4}")
            .AppendLine($"MetricHistory last .Gini = {lastSnapshot:F4}   (history count {engine.Economy.MetricHistory.Count})")
            .ToString());

        engine.Shutdown();
    }
}
