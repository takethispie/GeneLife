using Genelife.Components.Social;

namespace Genelife.Social;

/// <summary>
/// Venue configuration. Opening hours are times of day ("07:00") and the
/// real-time throttles are durations in ms/s (see
/// <see cref="SimulationClock.ParseDuration"/>) — never raw ticks — so a calendar
/// rescale changes the hours' meaning with the clock while the anti-spam
/// throttles (which ride the loop's tick rate, not the calendar) stay put.
/// </summary>
public sealed class VenueOptions
{
    public int CafeCapacity { get; set; } = 8;
    public int ParkCapacity { get; set; } = 20;
    public int CivicCapacity { get; set; } = 16;
    public int OfficeLobbyCapacity { get; set; } = 12;
    public int SchoolYardCapacity { get; set; } = 24;

    public string CafeOpen { get; set; } = "07:00";
    public string CafeClose { get; set; } = "22:00";
    public string ParkOpen { get; set; } = "06:00";
    public string ParkClose { get; set; } = "22:00";
    public string CivicOpen { get; set; } = "06:00";
    public string CivicClose { get; set; } = "22:00";
    public string OfficeLobbyOpen { get; set; } = "08:00";
    public string OfficeLobbyClose { get; set; } = "18:00";
    public string SchoolYardOpen { get; set; } = "08:00";
    public string SchoolYardClose { get; set; } = "15:00";

    // Real-time throttles: ride the loop's tick rate, NOT the calendar.
    public string ActivityCooldown { get; set; } = "250ms";
    public string RejectionNoticeCooldown { get; set; } = "1250ms";
    public string RecentActivity { get; set; } = "5s";
    public int RecentActivityLimit { get; set; } = 8;
    public string ConfigureRefresh { get; set; } = "1250ms";

    public void Validate()
    {
        if (CafeCapacity < 1 || ParkCapacity < 1 || CivicCapacity < 1 ||
            OfficeLobbyCapacity < 1 || SchoolYardCapacity < 1)
            throw new InvalidOperationException("Venue capacities must be positive.");
        if (RecentActivityLimit < 1)
            throw new InvalidOperationException("Venue recent activity limit must be positive.");
    }
}

/// <summary>The venue configuration resolved to ticks against a clock.</summary>
public readonly record struct VenueTuning(
    int CafeOpen,
    int CafeClose,
    int ParkOpen,
    int ParkClose,
    int CivicOpen,
    int CivicClose,
    int OfficeLobbyOpen,
    int OfficeLobbyClose,
    int SchoolYardOpen,
    int SchoolYardClose,
    int CafeCapacity,
    int ParkCapacity,
    int CivicCapacity,
    int OfficeLobbyCapacity,
    int SchoolYardCapacity,
    int ActivityCooldown,
    int RejectionNoticeCooldown,
    int RecentActivity,
    int RecentActivityLimit,
    int ConfigureRefresh)
{
    public static VenueTuning Resolve(VenueOptions options, SimulationClock clock)
    {
        options.Validate();

        var tuning = new VenueTuning(
            clock.ParseTimeOfDay(options.CafeOpen),
            clock.ParseTimeOfDay(options.CafeClose),
            clock.ParseTimeOfDay(options.ParkOpen),
            clock.ParseTimeOfDay(options.ParkClose),
            clock.ParseTimeOfDay(options.CivicOpen),
            clock.ParseTimeOfDay(options.CivicClose),
            clock.ParseTimeOfDay(options.OfficeLobbyOpen),
            clock.ParseTimeOfDay(options.OfficeLobbyClose),
            clock.ParseTimeOfDay(options.SchoolYardOpen),
            clock.ParseTimeOfDay(options.SchoolYardClose),
            options.CafeCapacity,
            options.ParkCapacity,
            options.CivicCapacity,
            options.OfficeLobbyCapacity,
            options.SchoolYardCapacity,
            (int)clock.ParseDuration(options.ActivityCooldown),
            (int)clock.ParseDuration(options.RejectionNoticeCooldown),
            (int)clock.ParseDuration(options.RecentActivity),
            options.RecentActivityLimit,
            (int)clock.ParseDuration(options.ConfigureRefresh));

        if (tuning.ActivityCooldown < 0)
            throw new InvalidOperationException("Venue activity cooldown cannot be negative.");
        if (tuning.RecentActivity < 1)
            throw new InvalidOperationException("Venue recent activity window must be positive.");
        if (tuning.ConfigureRefresh < 1)
            throw new InvalidOperationException("Venue configure refresh interval must be positive.");

        return tuning;
    }

    public SocialVenue DefaultsFor(SocialVenueKind kind) => kind switch
    {
        SocialVenueKind.Cafe => new SocialVenue
        {
            Kind = kind,
            Capacity = CafeCapacity,
            OpenFromTick = CafeOpen,
            OpenToTick = CafeClose,
            Activities = VenueActivityMask.Sit | VenueActivityMask.Talk
                | VenueActivityMask.ShareMeal | VenueActivityMask.Cheer
        },
        SocialVenueKind.Park => new SocialVenue
        {
            Kind = kind,
            Capacity = ParkCapacity,
            OpenFromTick = ParkOpen,
            OpenToTick = ParkClose,
            Activities = VenueActivityMask.Sit | VenueActivityMask.Talk
                | VenueActivityMask.PlayGame | VenueActivityMask.Cheer
        },
        SocialVenueKind.Civic => new SocialVenue
        {
            Kind = kind,
            Capacity = CivicCapacity,
            OpenFromTick = CivicOpen,
            OpenToTick = CivicClose,
            Activities = VenueActivityMask.Sit | VenueActivityMask.Talk
                | VenueActivityMask.ShareMeal | VenueActivityMask.Cheer
        },
        SocialVenueKind.OfficeLobby => new SocialVenue
        {
            Kind = kind,
            Capacity = OfficeLobbyCapacity,
            OpenFromTick = OfficeLobbyOpen,
            OpenToTick = OfficeLobbyClose,
            Activities = VenueActivityMask.Sit | VenueActivityMask.Talk | VenueActivityMask.Cheer
        },
        _ => new SocialVenue
        {
            Kind = SocialVenueKind.SchoolYard,
            Capacity = SchoolYardCapacity,
            OpenFromTick = SchoolYardOpen,
            OpenToTick = SchoolYardClose,
            Activities = VenueActivityMask.Sit | VenueActivityMask.Talk
                | VenueActivityMask.PlayGame | VenueActivityMask.Cheer
        }
    };
}
