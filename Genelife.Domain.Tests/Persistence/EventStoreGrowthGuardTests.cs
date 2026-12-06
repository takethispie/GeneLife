using Genelife.Api.Persistence;

namespace Genelife.UnitTests.Persistence;

/// <summary>
/// The event-store growth guard (t_e2564c46). The PO's requirement is that the database is never
/// that big that fast, so the guard has to fire on the trajectory that produced the 47 GB store -
/// asserted here, not assumed.
/// </summary>
public class EventStoreGrowthGuardTests
{
    private static readonly DateTimeOffset Start = new(2026, 11, 30, 12, 0, 0, TimeSpan.Zero);

    /// <summary>The real baseline: +94,208 events/min measured on the fresh world.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_measured_94208_per_minute_baseline_trips_the_rate_guard()
    {
        var options = new EventStoreMaintenanceOptions();
        var previous = new EventStoreGrowthSample(693_742, Start);
        var current = new EventStoreGrowthSample(693_742 + 94_208, Start.AddMinutes(1));

        var assessment = EventStoreGrowthGuard.Evaluate(previous, current, options);

        Assert.True(assessment.RateExceeded);
        Assert.True(assessment.Breached);
        Assert.Equal(94_208d, assessment.EventsPerMinute, 0);
    }

    /// <summary>The shipped rate at the store's scale-up took ~16 hours to reach 47 GB.</summary>
    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(94_208d, true)]
    [InlineData(20_001d, true)]
    [InlineData(20_000d, false)]
    [InlineData(2_800d, false)]
    [InlineData(0d, false)]
    public void The_rate_guard_fires_above_the_budget_only(double eventsPerMinute, bool expected)
    {
        var options = new EventStoreMaintenanceOptions();
        var previous = new EventStoreGrowthSample(1_000_000, Start);
        var current = new EventStoreGrowthSample(1_000_000 + (long)eventsPerMinute, Start.AddMinutes(1));

        var assessment = EventStoreGrowthGuard.Evaluate(previous, current, options);

        Assert.Equal(expected, assessment.RateExceeded);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_size_guard_fires_above_the_row_ceiling()
    {
        var options = new EventStoreMaintenanceOptions();
        var previous = new EventStoreGrowthSample(0, Start);
        var current = new EventStoreGrowthSample(options.MaxEvents + 1, Start.AddMinutes(1));

        var assessment = EventStoreGrowthGuard.Evaluate(previous, current, options);

        Assert.True(assessment.SizeExceeded);
        Assert.True(assessment.Breached);
    }

    /// <summary>A retention sweep or a world reset shrinks the store; that is not a breach.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Shrinking_the_store_is_not_a_breach()
    {
        var options = new EventStoreMaintenanceOptions();
        var previous = new EventStoreGrowthSample(5_000_000, Start);
        var current = new EventStoreGrowthSample(1_000, Start.AddMinutes(5));

        var assessment = EventStoreGrowthGuard.Evaluate(previous, current, options);

        Assert.False(assessment.Breached);
        Assert.True(assessment.EventsPerMinute < 0);
    }

    /// <summary>A zero-minute interval cannot produce a rate, so it must not divide by zero.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_zero_length_interval_does_not_divide_by_zero()
    {
        var options = new EventStoreMaintenanceOptions();
        var sample = new EventStoreGrowthSample(1_000, Start);

        var assessment = EventStoreGrowthGuard.Evaluate(sample, sample, options);

        Assert.Equal(0d, assessment.EventsPerMinute);
        Assert.False(assessment.Breached);
    }

    /// <summary>A budget of zero disables that half of the guard rather than firing on everything.</summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_disabled_threshold_never_fires()
    {
        var options = new EventStoreMaintenanceOptions { MaxEventsPerMinute = 0, MaxEvents = 0 };
        var previous = new EventStoreGrowthSample(0, Start);
        var current = new EventStoreGrowthSample(90_000_000, Start.AddMinutes(1));

        var assessment = EventStoreGrowthGuard.Evaluate(previous, current, options);

        Assert.False(assessment.Breached);
    }
}
