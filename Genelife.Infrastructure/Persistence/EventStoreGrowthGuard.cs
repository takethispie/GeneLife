namespace Genelife.Api.Persistence;

/// <summary>
/// One measurement of the event store's size, with the time it was taken, so a later sample
/// can turn the pair into a growth rate.
/// </summary>
public readonly record struct EventStoreGrowthSample(long EventCount, DateTimeOffset At);

/// <summary>
/// The outcome of a growth check. <see cref="Breached"/> is what the background sweep logs.
/// </summary>
public sealed record EventStoreGrowthAssessment(
    long EventCount,
    double EventsPerMinute,
    bool RateExceeded,
    bool SizeExceeded)
{
    public bool Breached => RateExceeded || SizeExceeded;
}

/// <summary>
/// The growth guard. Pure, so the budget can be proven against the original trajectory rather
/// than asserted: at the t_e2564c46 baseline of 94,208 events/min the rate check fires hard
/// against a 20,000/min budget, minutes after the firehose starts and hours before 47 GB.
/// </summary>
public static class EventStoreGrowthGuard
{
    /// <summary>
    /// Compares two samples against the configured budget. A negative rate (rows removed by
    /// retention or a reset) is not a breach.
    /// </summary>
    public static EventStoreGrowthAssessment Evaluate(
        EventStoreGrowthSample previous,
        EventStoreGrowthSample current,
        EventStoreMaintenanceOptions options)
    {
        var minutes = (current.At - previous.At).TotalMinutes;
        var rate = minutes > 0
            ? (current.EventCount - previous.EventCount) / minutes
            : 0d;

        var rateExceeded = options.MaxEventsPerMinute > 0 && rate > options.MaxEventsPerMinute;
        var sizeExceeded = options.MaxEvents > 0 && current.EventCount > options.MaxEvents;

        return new EventStoreGrowthAssessment(current.EventCount, rate, rateExceeded, sizeExceeded);
    }
}
