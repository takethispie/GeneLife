using Genelife;
using Genelife.Components.Social;
using Genelife.Economy;
using Genelife.Family;
using Genelife.Social;

namespace Genelife.UnitTests;

/// <summary>
/// The clock's duration vocabulary: config values are expressed in units
/// (days/months/years and real-time ms/s/min/h) and resolve to ticks against the
/// clock, so a calendar rescale stretches calendar durations with it while the
/// real-time throttles (which ride the loop's tick rate) stay put.
/// </summary>
public class SimulationClockDurationTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void CalendarUnitsResolveAgainstTheCalendar()
    {
        var clock = SimulationClock.Default;

        Assert.Equal(clock.TicksPerMonth, clock.ParseDuration("1 month"));
        Assert.Equal(clock.TicksPerMonth * 6, clock.ParseDuration("6 months"));
        Assert.Equal(clock.TicksPerYear, clock.ParseDuration("1 year"));
        Assert.Equal(clock.TicksPerDay, clock.ParseDuration("1 day"));
        Assert.Equal(clock.TicksPerMonth, clock.TicksInMonths(1));
        Assert.Equal(clock.TicksPerYear, clock.TicksInYears(1));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void RealTimeUnitsResolveAgainstTheTickRate()
    {
        var clock = SimulationClock.Default;

        Assert.Equal(clock.TicksPerSecond, clock.ParseDuration("1 s"));
        Assert.Equal(clock.TicksPerSecond / 4, clock.ParseDuration("250ms"));
        Assert.Equal(clock.TicksPerSecond * 60, clock.ParseDuration("1 min"));
        Assert.Equal(clock.TicksInHours(1), clock.ParseDuration("1 h"));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void TimeOfDayResolvesToATickWithinTheDay()
    {
        var clock = SimulationClock.Default;

        Assert.Equal(2_800, clock.ParseTimeOfDay("07:00"));
        Assert.Equal(8_800, clock.ParseTimeOfDay("22:00"));
        Assert.Equal(3_600, clock.ParseTimeOfDay("09:00"));
        Assert.Equal(clock.TicksPerDay / 2, clock.DayFraction(0.5));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void TheDayIsTheVenueDayAndIsConsistentWithTheMonth()
    {
        var clock = SimulationClock.Default;

        // The venue day IS the clock's day — one time base, not two.
        Assert.Equal(9_600, clock.TicksPerDay);
        Assert.Equal(clock.TicksPerMonth, clock.TicksInDays(clock.DaysPerMonth));
        Assert.Equal(30, clock.DaysPerMonth);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void TheVocabularyRescalesWithTheCalendarButNotWithTheTickRate()
    {
        var standard = SimulationClock.Default;
        var doubled = new SimulationClock(new SimulationClockOptions
        {
            TicksPerMonth = 576_000,
            TicksPerPayCycle = 1_728_000,
            TicksPerYear = 6_912_000,
            DaysPerMonth = 30
        });

        // Calendar durations follow the calendar...
        Assert.Equal(standard.ParseDuration("1 month") * 2, doubled.ParseDuration("1 month"));
        Assert.Equal(standard.ParseDuration("1 day") * 2, doubled.ParseDuration("1 day"));

        // ...real-time throttles do NOT (they ride the unchanged tick rate).
        Assert.Equal(standard.ParseDuration("250ms"), doubled.ParseDuration("250ms"));
        Assert.Equal(standard.ParseDuration("5s"), doubled.ParseDuration("5s"));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void AnUnrecognisedDurationFailsLoudly()
    {
        var clock = SimulationClock.Default;

        Assert.Throws<FormatException>(() => clock.ParseDuration("288000"));
        Assert.Throws<FormatException>(() => clock.ParseDuration("soon"));
        Assert.Throws<FormatException>(() => clock.ParseTimeOfDay("25:00"));
    }

    // ---- Identical behaviour at current values -------------------------------
    // Every migrated duration resolves to EXACTLY the tick literal it replaced.

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void SocialGraphDurationsMatchTheOldTickLiterals()
    {
        var durations = SocialGraphDurations.Resolve(new SocialGraphOptions(), SimulationClock.Default);

        Assert.Equal(288_000, durations.FriendRequestLifetime);   // was 1 month
        Assert.Equal(1_728_000, durations.FriendDeclineCooldown); // was 6 months
        Assert.Equal(1_728_000, durations.ReportDedupeWindow);    // was 6 months
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void ModerationDurationsMatchTheOldTickLiterals()
    {
        var durations = ModerationDurations.Resolve(new ModerationOptions(), SimulationClock.Default);

        Assert.Equal(864_000, durations.DefaultMute);
        Assert.Equal(864_000, durations.DefaultSuspendChat);
        Assert.Equal(3_456_000, durations.ReportRetention);
        Assert.Equal(6_912_000, durations.ActionRetention);
        Assert.Equal(3_456_000, durations.ReportWindow);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void PlayerRelationshipDurationsMatchTheOldTickLiterals()
    {
        var durations = PlayerRelationshipDurations.Resolve(
            new PlayerRelationshipOptions(), SimulationClock.Default);

        Assert.Equal(288_000, durations.InvitationLifetime);
        Assert.Equal(1_728_000, durations.DeclineCooldown);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void VenueTuningMatchesTheOldTickLiterals()
    {
        var tuning = VenueTuning.Resolve(new VenueOptions(), SimulationClock.Default);

        Assert.Equal(2_800, tuning.CafeOpen);   // 07:00
        Assert.Equal(8_800, tuning.CafeClose);  // 22:00
        Assert.Equal(2_400, tuning.ParkOpen);   // 06:00
        Assert.Equal(8_800, tuning.ParkClose);
        Assert.Equal(2_400, tuning.CivicOpen);
        Assert.Equal(8_800, tuning.CivicClose);
        Assert.Equal(3_200, tuning.OfficeLobbyOpen);
        Assert.Equal(7_200, tuning.OfficeLobbyClose);
        Assert.Equal(3_200, tuning.SchoolYardOpen);
        Assert.Equal(6_000, tuning.SchoolYardClose);

        Assert.Equal(5, tuning.ActivityCooldown);            // 250ms
        Assert.Equal(25, tuning.RejectionNoticeCooldown);    // 1250ms
        Assert.Equal(100, tuning.RecentActivity);            // 5s
        Assert.Equal(25, tuning.ConfigureRefresh);           // 1250ms

        // The default cafe venue carries the same opening positions as before.
        var cafe = tuning.DefaultsFor(SocialVenueKind.Cafe);
        Assert.Equal(2_800, cafe.OpenFromTick);
        Assert.Equal(8_800, cafe.OpenToTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void EconomyAndDigestDurationsMatchTheOldTickLiterals()
    {
        Assert.Equal(288_000,
            SimulationClock.Default.ParseDuration(new EconomyOptions().BasicIncomeInterval));
        Assert.Equal(864_000,
            SimulationClock.Default.ParseDuration(new EconomyOptions().RepostDelay));
    }
}
