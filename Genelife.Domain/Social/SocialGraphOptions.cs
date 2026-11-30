namespace Genelife.Social;

/// <summary>
/// Social-graph durations, expressed in clock units (see
/// <see cref="SimulationClock.ParseDuration"/>) and resolved against the clock so
/// a calendar rescale stretches them with it instead of silently changing what a
/// raw tick literal means.
/// </summary>
public sealed class SocialGraphOptions
{
    public string FriendRequestLifetime { get; set; } = "1 month";
    public string FriendDeclineCooldown { get; set; } = "6 months";
    public string ReportDedupeWindow { get; set; } = "6 months";
}

/// <summary>The social-graph durations resolved to ticks against a clock.</summary>
public readonly record struct SocialGraphDurations(
    int FriendRequestLifetime,
    int FriendDeclineCooldown,
    int ReportDedupeWindow)
{
    public static SocialGraphDurations Resolve(SocialGraphOptions options, SimulationClock clock)
    {
        var durations = new SocialGraphDurations(
            (int)clock.ParseDuration(options.FriendRequestLifetime),
            (int)clock.ParseDuration(options.FriendDeclineCooldown),
            (int)clock.ParseDuration(options.ReportDedupeWindow));

        if (durations.FriendRequestLifetime < 1)
            throw new InvalidOperationException("FriendRequestLifetime must be positive.");
        if (durations.FriendDeclineCooldown < 0)
            throw new InvalidOperationException("FriendDeclineCooldown cannot be negative.");
        if (durations.ReportDedupeWindow < 0)
            throw new InvalidOperationException("ReportDedupeWindow cannot be negative.");

        return durations;
    }
}
