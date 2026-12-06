using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Life;
using Genelife.Map;

namespace Genelife.UnitTests.Services;

/// <summary>
/// The per-genos, day-scoped action ledger behind <c>GET /api/genos/{networkId}/day</c> — the one
/// timeline the ribbon draws. These drive the ledger directly: a span is closed when it ends, a stuck
/// span is closed at its duration, and a day rollover empties it instead of leaving yesterday behind.
/// </summary>
public class GenosActionLedgerTests
{
    private const long Day = 2880;

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_completed_action_is_closed_at_the_tick_the_next_action_starts()
    {
        var ledger = new GenosActionLedger();

        ledger.Observe("eat", 100, durationTicks: 40, dayStartTick: 0);
        ledger.Observe("idle", 120, durationTicks: 0, dayStartTick: 0);

        var entry = Assert.Single(ledger.Closed);
        Assert.Equal("eat", entry.ActionType);
        Assert.Equal(100, entry.StartTick);
        Assert.Equal(120, entry.EndTick);
        Assert.False(ledger.HasOpen);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_action_that_never_completes_is_closed_at_its_duration()
    {
        var ledger = new GenosActionLedger();

        ledger.Observe("eat", 100, durationTicks: 40, dayStartTick: 0);

        // Still inside its duration: still the action in flight, no closed entry yet.
        ledger.Observe("eat", 139, durationTicks: 40, dayStartTick: 0);
        Assert.True(ledger.HasOpen);
        Assert.Empty(ledger.Closed);

        // The duration elapses and no completion ever arrives: the span is closed AT its duration,
        // not stretched to the tick we noticed.
        ledger.Observe("idle", 300, durationTicks: 0, dayStartTick: 0);

        var entry = Assert.Single(ledger.Closed);
        Assert.Equal(100, entry.StartTick);
        Assert.Equal(140, entry.EndTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_late_completion_cannot_stretch_a_span_past_its_expected_end()
    {
        var ledger = new GenosActionLedger();

        ledger.Start("eat", tick: 100, durationTicks: 40);
        ledger.Close(tick: 5_000);

        var entry = Assert.Single(ledger.Closed);
        Assert.Equal(100, entry.StartTick);
        Assert.Equal(140, entry.EndTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_duration_less_action_runs_until_the_action_actually_changes()
    {
        var ledger = new GenosActionLedger();

        // An action whose length the sim never announces: its expected end is its start, which
        // promises no forward span. It must stay open — and unpromised — until the action changes.
        ledger.Observe("work", 100, durationTicks: 0, dayStartTick: 0);
        Assert.True(ledger.HasOpen);
        Assert.Equal(100, ledger.OpenStartTick);
        Assert.Equal(100, ledger.OpenExpectedEndTick);

        ledger.Observe("work", 500, durationTicks: 0, dayStartTick: 0);
        Assert.True(ledger.HasOpen);
        Assert.Empty(ledger.Closed);

        ledger.Observe("idle", 575, durationTicks: 0, dayStartTick: 0);

        var entry = Assert.Single(ledger.Closed);
        Assert.Equal("work", entry.ActionType);
        Assert.Equal(100, entry.StartTick);
        Assert.Equal(575, entry.EndTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_span_that_learns_its_duration_a_tick_late_keeps_its_start_and_gains_its_end()
    {
        var ledger = new GenosActionLedger();

        // The observer runs before the system that assigns a shift's length, so the span is visible
        // one tick before its duration is: the open block must not be a zero-width sliver for ever.
        ledger.Observe("work", 100, durationTicks: 0, dayStartTick: 0);
        Assert.Equal(100, ledger.OpenExpectedEndTick);

        ledger.Observe("work", 101, durationTicks: 75, dayStartTick: 0);

        Assert.True(ledger.HasOpen);
        Assert.Equal("work", ledger.OpenAction);
        Assert.Equal(100, ledger.OpenStartTick);
        Assert.Equal(175, ledger.OpenExpectedEndTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Learning_the_duration_does_not_splice_a_second_span_at_the_expected_end()
    {
        var ledger = new GenosActionLedger();

        ledger.Observe("work", 100, durationTicks: 0, dayStartTick: 0);
        ledger.Observe("work", 101, durationTicks: 75, dayStartTick: 0);

        // Still the same action on the tick its duration elapses: closed at its duration, and NOT
        // re-opened for that tick (that would leave a one-tick phantom block on the strip).
        ledger.Observe("work", 175, durationTicks: 75, dayStartTick: 0);
        Assert.False(ledger.HasOpen);

        ledger.Observe("idle", 176, durationTicks: 0, dayStartTick: 0);

        var entry = Assert.Single(ledger.Closed);
        Assert.Equal("work", entry.ActionType);
        Assert.Equal(100, entry.StartTick);
        Assert.Equal(175, entry.EndTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Pruning_drops_the_previous_day_and_the_strip_starts_empty()
    {
        var ledger = new GenosActionLedger();

        ledger.Observe("eat", 100, durationTicks: 40, dayStartTick: 0);
        ledger.Observe("idle", 140, durationTicks: 0, dayStartTick: 0);
        Assert.Single(ledger.Closed);

        // The day rolls over: yesterday's span is dropped, not carried onto today's strip.
        ledger.Observe("idle", Day, durationTicks: 0, dayStartTick: Day);
        Assert.Empty(ledger.Closed);
        Assert.False(ledger.HasOpen);

        // Today fills again as actions land.
        ledger.Observe("eat", Day + 50, durationTicks: 40, dayStartTick: Day);
        ledger.Observe("idle", Day + 90, durationTicks: 0, dayStartTick: Day);

        var entry = Assert.Single(ledger.Closed);
        Assert.Equal(Day + 50, entry.StartTick);
        Assert.Equal(Day + 90, entry.EndTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_open_span_started_yesterday_survives_the_rollover_as_the_current_action()
    {
        var ledger = new GenosActionLedger();

        ledger.Observe("work", Day - 100, durationTicks: 0, dayStartTick: 0);
        ledger.Observe("work", Day, durationTicks: 0, dayStartTick: Day);

        Assert.True(ledger.HasOpen);
        Assert.Equal("work", ledger.OpenAction);
        Assert.Equal(Day - 100, ledger.OpenStartTick);
        Assert.Empty(ledger.Closed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_store_only_answers_for_genoses_the_world_has_seen()
    {
        var store = new GenosActionLedgerStore();

        Assert.False(store.TryGet(42, out _));

        store.For(42).Observe("eat", 0, durationTicks: 40, dayStartTick: 0);
        Assert.True(store.TryGet(42, out var ledger));
        Assert.Equal("eat", ledger.OpenAction);

        // A genos that did not live through the day is forgotten; a live one is kept.
        store.For(43);
        Assert.Equal(1, store.RetainOnly(new HashSet<ulong> { 43 }));
        Assert.False(store.TryGet(42, out _));
        Assert.True(store.TryGet(43, out _));
    }

    /// <summary>
    /// End to end over a real ticking world: the ledger fills with closed spans carrying real ticks and
    /// keeps the action in flight as the current span.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_running_world_fills_the_day_ledger_with_real_spans()
    {
        using var engine = NewEngine(seed: 20261202, extent: 256);
        engine.Initialize();
        engine.GeneratePopulation(120, 20261202);

        for (var t = 0L; t < 2_400; t++)
            engine.Tick(1f);

        var networkId = FirstGenosNetworkId(engine);
        var day = engine.BuildGenosDay(networkId);

        Assert.NotNull(day);
        Assert.Equal(networkId, day!.NetworkId);
        Assert.Equal(day.AsOfTick - day.AsOfTick % day.TicksPerDay, day.DayStartTick);

        Assert.True(day.Entries.Count > 0, "a world that has ticked a while must have closed spans");
        foreach (var entry in day.Entries)
        {
            Assert.False(string.IsNullOrEmpty(entry.ActionType));
            Assert.True(entry.EndTick >= entry.StartTick, "a span must not run backwards");
            Assert.True(entry.StartTick >= day.DayStartTick, "entries are the current day only");
            Assert.True(entry.EndTick <= day.AsOfTick, "a closed span cannot end in the future");
        }

        Assert.Equal(
            day.Entries.Select(e => e.StartTick).OrderBy(t => t),
            day.Entries.Select(e => e.StartTick));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_live_genos_with_nothing_recorded_yet_gets_an_empty_day_not_a_404()
    {
        using var engine = NewEngine(seed: 5, extent: 256);
        engine.Initialize();
        engine.GeneratePopulation(60, 5);

        var networkId = FirstGenosNetworkId(engine);
        var day = engine.BuildGenosDay(networkId);

        Assert.NotNull(day);
        Assert.Empty(day!.Entries);
        Assert.Null(day.Current);
        Assert.Equal(day.AsOfTick - day.AsOfTick % day.TicksPerDay, day.DayStartTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void An_unknown_genos_has_no_day()
    {
        using var engine = NewEngine(seed: 3, extent: 256);
        engine.Initialize();

        Assert.Null(engine.BuildGenosDay(987_654_321));
    }

    private static ulong FirstGenosNetworkId(SimulationEngine engine) =>
        engine.ExecuteWithWorld(world =>
        {
            var query = new QueryDescription().WithAll<NetworkId, Lifecycle>();
            var found = 0UL;
            world.Query(in query, (ref NetworkId networkId) =>
            {
                if (found == 0)
                    found = networkId.Value;
            });
            return found;
        });

    private static SimulationEngine NewEngine(int seed, int extent) =>
        new()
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
}
