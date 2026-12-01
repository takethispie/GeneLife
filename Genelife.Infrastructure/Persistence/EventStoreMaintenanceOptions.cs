namespace Genelife.Api.Persistence;

/// <summary>
/// Policy for the event-store maintenance sweep (t_e2564c46). The store is append-only and
/// nothing pruned it, so this carries the two things the PO asked for: a growth BUDGET that
/// makes a runaway visible long before the database is huge, and a RETENTION policy that
/// bounds the store without a human touching it.
/// </summary>
public sealed class EventStoreMaintenanceOptions
{
    public const string SectionName = "EventStoreMaintenance";

    /// <summary>Master switch for the background sweep.</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>How often the sweep samples growth and applies retention.</summary>
    public int SweepMinutes { get; set; } = 5;

    /// <summary>
    /// Warn when the store grows faster than this many rows per minute. The t_e2564c46 baseline
    /// measured 94,208 events/min, so this budget fires roughly 5x below the firehose that
    /// produced the 47 GB database. 0 disables the rate check.
    /// </summary>
    public int MaxEventsPerMinute { get; set; } = 20_000;

    /// <summary>Warn when the store holds more than this many rows. 0 disables the size check.</summary>
    public long MaxEvents { get; set; } = 10_000_000;

    /// <summary>Delete events older than this many days. 0 disables age-based retention.</summary>
    public int RetentionDays { get; set; } = 7;

    /// <summary>Delete at most this many rows per statement, so a sweep never locks the table for long.</summary>
    public int DeleteBatchSize { get; set; } = 20_000;

    /// <summary>Stop one sweep after this many deleted rows, so a first run against a huge store is bounded.</summary>
    public long MaxDeletesPerSweep { get; set; } = 2_000_000;
}
