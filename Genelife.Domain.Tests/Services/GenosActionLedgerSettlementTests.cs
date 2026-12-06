using Genelife.Api.Services;

namespace Genelife.UnitTests.Services;

/// <summary>
/// The phantom-open-span regression (t_be815b97): a span is closed on the tick that ends it, not only
/// when the same genos' next action starts. The live trigger is a genos who dies (or is despawned)
/// mid-action: the ledger observer only walks LIVING genoses, so nothing ever closed his span and
/// <c>GET /api/genos/{id}/day</c> kept returning an action the simulation had long ended.
///
/// <para>The settle/sweep rule is asserted here on the ledger and the store. The live-world witnesses of
/// the same rule arrange a generated population, so they are not unit tests and are not asserted in this
/// project.</para>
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
}
