using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Life;
using Genelife.Map;

namespace Genelife.UnitTests.Services;

/// <summary>
/// The phantom-open-span regression (t_be815b97): a span is closed on the tick that ends it, not only
/// when the same genos' next action starts. The live trigger is a genos who dies (or is despawned)
/// mid-action: the ledger observer only walks LIVING genoses, so nothing ever closed his span and
/// <c>GET /api/genos/{id}/day</c> kept returning an action the simulation had long ended.
/// </summary>
public class GenosActionLedgerSettlementTests
{
    private const long Day = 2880;

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_ledger_whose_genos_vanished_is_settled_at_the_tick_it_is_last_seen()
    {
        var ledger = new GenosActionLedger();

        ledger.Observe("sleep", 100, durationTicks: 160, dayStartTick: 0);

        // The genos died mid-sleep: no further action transition will ever arrive.
        Assert.True(ledger.Settle(tick: 140, dayStartTick: 0));

        // The declared end is still ahead of the settle tick, so the span is closed where it stopped.
        var entry = Assert.Single(ledger.Closed);
        Assert.Equal("sleep", entry.ActionType);
        Assert.Equal(100, entry.StartTick);
        Assert.Equal(140, entry.EndTick);
        Assert.False(ledger.HasOpen);

        // Settling an idle ledger is a no-op, so the sweep is safe to run every tick.
        Assert.False(ledger.Settle(tick: 141, dayStartTick: 0));
        Assert.Single(ledger.Closed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Settling_a_span_after_its_declared_end_closes_it_at_that_end()
    {
        var ledger = new GenosActionLedger();

        ledger.Observe("sleep", 100, durationTicks: 160, dayStartTick: 0);
        ledger.Settle(tick: 9_000, dayStartTick: 0);

        var entry = Assert.Single(ledger.Closed);
        Assert.Equal(100, entry.StartTick);
        Assert.Equal(260, entry.EndTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_span_that_ended_before_the_new_day_is_dropped_instead_of_carried_over()
    {
        var ledger = new GenosActionLedger();

        // Sleep starts yesterday and ENDS yesterday (before the boundary at Day).
        ledger.Observe("sleep", Day - 1_000, durationTicks: 160, dayStartTick: 0);
        ledger.Observe("idle", Day, durationTicks: 0, dayStartTick: Day);

        Assert.False(ledger.HasOpen);
        Assert.Empty(ledger.Closed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_span_still_running_across_the_boundary_stays_the_current_action()
    {
        var ledger = new GenosActionLedger();

        // Started yesterday, ends inside today: the genos really is still asleep at the boundary.
        ledger.Observe("sleep", Day - 100, durationTicks: 300, dayStartTick: 0);
        ledger.Observe("sleep", Day, durationTicks: 300, dayStartTick: Day);

        Assert.True(ledger.HasOpen);
        Assert.Equal("sleep", ledger.OpenAction);
        Assert.Equal(Day - 100, ledger.OpenStartTick);
        Assert.Empty(ledger.Closed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_store_sweep_settles_only_the_genoses_it_did_not_observe()
    {
        var store = new GenosActionLedgerStore();

        store.For(1).Observe("eat", 100, durationTicks: 40, dayStartTick: 0);
        store.For(2).Observe("eat", 100, durationTicks: 40, dayStartTick: 0);

        var closed = store.SettleUnseen(new HashSet<ulong> { 1 }, tick: 110, dayStartTick: 0);

        Assert.Equal(1, closed);
        Assert.True(store.For(1).HasOpen);
        Assert.False(store.For(2).HasOpen);
        Assert.Single(store.For(2).Closed);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_live_world_never_reports_a_current_span_whose_declared_end_has_passed()
    {
        using var engine = new SimulationEngine
        {
            MapOptions = new MapOptions
            {
                MapId = "world",
                Version = 1,
                Seed = 20261202,
                Width = 256,
                Height = 256,
                TileSize = 1f
            },
            RandomSeed = 20261202,
            SnapshotsEnabled = false
        };

        engine.Initialize();
        engine.GeneratePopulation(120, 20261202);

        // Long enough to cross a day boundary AND to lose genoses mid-action.
        for (var t = 0L; t < 12_000; t++)
            engine.Tick(1f);

        var ids = engine.ExecuteWithWorld(world =>
        {
            var query = new QueryDescription().WithAll<NetworkId>();
            var found = new List<ulong>();
            world.Query(in query, (ref NetworkId networkId) => found.Add(networkId.Value));
            return found;
        });

        var phantoms = new List<string>();
        foreach (var id in ids)
        {
            var current = engine.BuildGenosDay(id)?.Current;
            if (current is null || current.ExpectedEndTick <= current.StartTick)
                continue; // no declared end (duration-less): nothing to have expired

            var day = engine.BuildGenosDay(id)!;
            if (current.ExpectedEndTick <= day.AsOfTick)
                phantoms.Add($"{id}: {current.ActionType} {current.StartTick}..{current.ExpectedEndTick} asOf {day.AsOfTick}");
        }

        Assert.True(phantoms.Count == 0, string.Join("; ", phantoms));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_genos_who_dies_mid_action_leaves_no_phantom_current_in_the_live_world()
    {
        using var engine = new SimulationEngine
        {
            MapOptions = new MapOptions
            {
                MapId = "world",
                Version = 1,
                Seed = 20261202,
                Width = 256,
                Height = 256,
                TileSize = 1f
            },
            RandomSeed = 20261202,
            SnapshotsEnabled = false
        };

        engine.Initialize();
        engine.GeneratePopulation(120, 20261202);

        // Let actions start so the target really has an open span.
        for (var t = 0L; t < 6_000; t++)
            engine.Tick(1f);

        // Pick a genos that the ledger currently reports as being inside an action.
        var candidates = engine.ExecuteWithWorld(world =>
        {
            var query = new QueryDescription().WithAll<NetworkId>().WithNone<Dead>();
            var ids = new List<ulong>();
            world.Query(in query, (ref NetworkId networkId) => ids.Add(networkId.Value));
            return ids;
        });

        var target = candidates.FirstOrDefault(id => engine.BuildGenosDay(id)?.Current is not null);
        Assert.NotEqual(0UL, target);

        var before = engine.BuildGenosDay(target);
        Assert.NotNull(before);
        Assert.NotNull(before!.Current);

        // Death: exactly what DeathProcessingSystem does before it destroys the entity — the ledger
        // observer excludes Dead, so this is the tick the span must be settled on.
        var marked = engine.ExecuteWithWorld(world =>
        {
            var query = new QueryDescription().WithAll<NetworkId>().WithNone<Dead>();
            var found = false;
            world.Query(in query, (Entity entity, ref NetworkId networkId) =>
            {
                if (!found && networkId.Value == target)
                {
                    world.Add<Dead>(entity);
                    found = true;
                }
            });

            return found;
        });

        Assert.True(marked);
        engine.Tick(1f);

        var after = engine.BuildGenosDay(target);
        Assert.NotNull(after);
        Assert.Null(after!.Current);
    }
}
