using System.Text.Json;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Map;

namespace Genelife.UnitTests.Schedule;

/// <summary>
/// The day-ribbon schedule read model (GDD ch.07 §7.4 item 4; ch.08 §8.5(4)). It is a READ over
/// commitments the simulation already makes, so these tests drive the real engine and assert the
/// contract: three lanes, three states (never a fourth), determinism, freshness, and a reachable
/// empty case.
/// </summary>
public class ScheduleReadModelTests
{
    private const int Seed = 20261129;
    private const int Extent = 1024;
    private const int Population = 200;

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Schedule_carries_the_three_lanes_on_a_running_world()
    {
        var schedule = Run(ticks: 300);

        Assert.True(schedule.CommittedCount > 0, "committed lane must carry data on a running world");
        Assert.True(schedule.ScheduledCount > 0, "scheduled lane must carry data on a running world");
        Assert.True(schedule.RecordedCount > 0, "recorded lane must carry data on a running world");

        // Every block is a structured coded fact, never prose.
        Assert.All(schedule.Committed, b => Assert.StartsWith("action:", b.Code));
        Assert.All(schedule.Scheduled, b => Assert.True(
            b.Code.StartsWith("venue:", StringComparison.Ordinal) ||
            b.Code is "payday" or "rent_due",
            $"unexpected scheduled code '{b.Code}'"));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Committed_scheduled_and_recorded_are_all_reachable_in_one_world()
    {
        var schedule = Run(ticks: 300);

        var states = schedule.Committed.Concat(schedule.Scheduled).Concat(schedule.Recorded)
            .Select(b => b.State).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);

        Assert.Contains(ScheduleStates.Committed, states);
        Assert.Contains(ScheduleStates.Scheduled, states);
        Assert.Contains(ScheduleStates.Recorded, states);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void No_fourth_state_exists_anywhere_in_the_path()
    {
        var schedule = Run(ticks: 300);

        foreach (var block in schedule.Committed.Concat(schedule.Scheduled).Concat(schedule.Recorded))
            Assert.True(
                block.State is ScheduleStates.Committed or ScheduleStates.Scheduled or ScheduleStates.Recorded,
                $"a fourth state is forbidden; saw '{block.State}'");
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Same_seed_produces_the_same_schedule_for_the_same_window()
    {
        var a = Run(ticks: 300);
        var b = Run(ticks: 300);

        Assert.Equal(JsonSerializer.Serialize(a), JsonSerializer.Serialize(b));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Schedule_is_stamped_with_the_world_tick_and_a_one_day_window()
    {
        var schedule = Run(ticks: 300);

        Assert.Equal(0, schedule.FromTick % schedule.TicksPerDay);
        Assert.Equal(schedule.TicksPerDay, schedule.ToTick - schedule.FromTick);
        Assert.InRange(schedule.AsOfTick, schedule.FromTick, schedule.ToTick - 1);
    }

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

    private static ScheduleStatus Run(long ticks)
    {
        using var engine = NewEngine(Seed, Extent);
        engine.Initialize();
        engine.GeneratePopulation(Population, Seed);
        for (var t = 0L; t < ticks; t++)
            engine.Tick(1f);
        return engine.GetWorldData().Schedule!;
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
