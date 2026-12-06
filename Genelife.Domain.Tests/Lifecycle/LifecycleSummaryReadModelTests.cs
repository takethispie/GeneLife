using Genelife.Api.Services;
using Genelife.Application.Systems;
using Genelife.Map;

namespace Genelife.UnitTests.LifeStages;

/// <summary>
/// t_b2bcf696: <c>BuildLifecycleSummary</c> pairs a LIVE count (<c>index.TotalLiving</c>) with the
/// ages read from the LAST YEARLY SNAPSHOT (<c>MetricHistory[^1]</c>) — two different moments. When
/// the live index reports no living genoses the snapshot describes a population that no longer
/// exists, so the summary must not serve its ages next to the empty count. Otherwise a collapsed
/// world reads as the contradictory "0 genoses but averageAge 49.89".
/// </summary>
public class LifecycleSummaryReadModelTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Summary_DoesNotServeSnapshotAges_WhenNoLivingGenoses()
    {
        using var engine = new SimulationEngine { MapOptions = MapOptions.Scaffold };
        engine.Initialize();
        engine.GeneratePopulation(30, 1);

        // Give the summary a real yearly snapshot to read: the load-bearing half of the pair.
        new PopulationMetricsSystem(engine.World!, engine.Economy!).Update(engine.CurrentTick);
        Assert.True(engine.BuildLifecycleSummary().AverageAge > 0,
            "baseline: with a living population and a snapshot, the ages are reported");

        // The live lifecycle index now reports an empty population while the stale snapshot remains.
        engine.Economy!.Life.Index.Clear();

        var summary = engine.BuildLifecycleSummary();

        Assert.Equal(0, summary.TotalGenoses);
        Assert.Equal(0m, summary.AverageAge);
        Assert.Equal(0m, summary.MedianAge);
        Assert.Equal(0m, summary.AverageHealth);
    }
}
