namespace Genelife.Social;

public enum ModerationActionKind : byte
{
    Warn,
    Mute,
    Block,
    RemoveMessage,
    CloseVenue,
    SuspendChat,
    Unmute,
    Unblock,
    ReopenVenue,
    ResumeChat
}

/// <summary>
/// Audited moderation decision. Evidence is copied into the action so report or
/// message deletion cannot erase the reason a moderator acted.
/// </summary>
public sealed record ModerationAction
{
    public Guid Id { get; init; }
    public Guid? ReportId { get; init; }
    public Guid? ReversesActionId { get; init; }
    public string ModeratorId { get; init; } = string.Empty;
    public string TargetPlayerId { get; init; } = string.Empty;
    public string? CounterpartyPlayerId { get; init; }
    public ModerationActionKind Kind { get; init; }
    public long DurationTicks { get; init; }
    public long CreatedTick { get; init; }
    public long? EndsTick { get; init; }
    public string Reason { get; init; } = string.Empty;
    public string? Evidence { get; init; }
    public Guid? MessageId { get; init; }
    public ulong? VenueNetworkId { get; init; }
}

public sealed record ModerationRequest(
    ModerationActionKind Kind,
    string TargetPlayerId,
    string Reason,
    Guid? ReportId = null,
    long DurationTicks = 0,
    Guid? MessageId = null,
    ulong? VenueNetworkId = null);

public sealed record ModerationResult(
    bool Applied,
    string? Code,
    string? Message,
    ModerationAction? Action)
{
    public static ModerationResult Reject(string code, string message) =>
        new(false, code, message, null);
}

public sealed record ModerationQueueItem(
    SocialReport Report,
    int TargetReportCount,
    int DistinctReporters);

public sealed record RepeatOffender(
    string PlayerId,
    int ReportCount,
    int DistinctReporters,
    long OldestReportTick);

public sealed record ModerationQueue(
    IReadOnlyList<ModerationQueueItem> Items,
    IReadOnlyList<RepeatOffender> RepeatOffenders);

public sealed class ModerationOptions
{
    // Durations in clock units (see SimulationClock.ParseDuration); resolved
    // against the clock by ModerationDurations.Resolve.
    public string DefaultMute { get; set; } = "3 months";
    public string DefaultSuspendChat { get; set; } = "3 months";
    public string ReportRetention { get; set; } = "1 year";
    public string ActionRetention { get; set; } = "2 years";
    public string ReportWindow { get; set; } = "1 year";
    public int RepeatOffenderThreshold { get; set; } = 3;
    public int QueueTake { get; set; } = 100;
    public int RetentionSweepMinutes { get; set; } = 60;

    public void Validate()
    {
        if (RepeatOffenderThreshold < 2)
            throw new InvalidOperationException("Moderation report threshold is invalid.");
        if (QueueTake < 1 || RetentionSweepMinutes < 1)
            throw new InvalidOperationException("Moderation queue and retention settings are invalid.");
    }
}

/// <summary>The moderation durations resolved to ticks against a clock.</summary>
public readonly record struct ModerationDurations(
    long DefaultMute,
    long DefaultSuspendChat,
    long ReportRetention,
    long ActionRetention,
    long ReportWindow)
{
    public static ModerationDurations Resolve(ModerationOptions options, SimulationClock clock)
    {
        options.Validate();

        var durations = new ModerationDurations(
            clock.ParseDuration(options.DefaultMute),
            clock.ParseDuration(options.DefaultSuspendChat),
            clock.ParseDuration(options.ReportRetention),
            clock.ParseDuration(options.ActionRetention),
            clock.ParseDuration(options.ReportWindow));

        if (durations.DefaultMute < 1 || durations.DefaultSuspendChat < 1)
            throw new InvalidOperationException("Moderation default durations must be positive.");
        if (durations.ReportRetention < 1 || durations.ActionRetention < durations.ReportRetention)
            throw new InvalidOperationException("Moderation action retention must cover report retention.");
        if (durations.ReportWindow < 1)
            throw new InvalidOperationException("Moderation report window is invalid.");

        return durations;
    }
}

public sealed record SocialRestriction(
    Guid ActionId,
    string PlayerId,
    long UntilTick,
    bool ChatBlocked,
    bool ActivityBlocked,
    bool InvitationsBlocked,
    string Reason,
    long CreatedTick);
