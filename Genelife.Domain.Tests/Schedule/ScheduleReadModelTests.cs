using Genelife.Api.Services;
using Genelife.Map;

namespace Genelife.UnitTests.Schedule;

/// <summary>
/// The day-ribbon schedule read model (GDD ch.07 §7.4 item 4; ch.08 §8.5(4)). It is a READ over
/// commitments the simulation already makes.
///
/// <para>The three lanes, the three states (never a fourth), determinism and freshness can only be
/// asserted on a world with a population, which is not a unit test and is not asserted in this project.
/// What belongs here is the reachable empty case, which needs no population at all.</para>
/// </summary>
public class ScheduleReadModelTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_world_with_nothing_scheduled_yields_three_empty_lanes()
    {
        using var engine = NewEngine(seed: 7, extent: 256);
        engine.Initialize();

        var schedule = engine.GetWorldData().Schedule;

        Assert.NotNull(schedule);
        Assert.True(schedule!.IsEmpty, "a world with no venues, no actions and no events must stay empty");
        Assert.Equal(0, schedule.CommittedCount);
        Assert.Equal(0, schedule.ScheduledCount);
        Assert.Equal(0, schedule.RecordedCount);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_stopped_engine_still_returns_a_stamped_but_empty_schedule()
    {
        using var engine = NewEngine(seed: 1, extent: 256);
        var schedule = engine.GetWorldData().Schedule;

        Assert.NotNull(schedule);
        Assert.True(schedule!.IsEmpty);
        Assert.True(schedule.AsOfTick >= schedule.FromTick);
    }

    private static SimulationEngine NewEngine(int seed, int extent) =>
        new(eventConsumerProbe: new AlwaysOnProbe())
        {
            MapOptions = new MapOptions
            {
                MapId = "world",
                Version = 1,
                Seed = seed,
                Width = extent,
                Height = extent,
                TileSize = 1f
            },
            RandomSeed = seed,
            SnapshotsEnabled = false
        };

    private sealed class AlwaysOnProbe : IEventConsumerProbe
    {
        public bool HasConsumer => true;
    }
}
