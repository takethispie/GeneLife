using Genelife;

namespace Genelife.UnitTests;

/// <summary>
/// The calendar's day-of-month, item 43: the HUD clock prints the day number, and the day is the
/// SERVER's arithmetic — <see cref="SimulationClock.DayOfMonth"/> over
/// <see cref="SimulationClock.TicksPerDay"/> within a month. A client that restated a 30-day month
/// would be a second copy of the calendar; publishing <c>day</c> on <c>GET /api/data</c> is what
/// lets it print the number instead.
/// </summary>
public class SimulationClockDayTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void TheDayStartsAtOneAndAdvancesEveryDayLength()
    {
        var clock = SimulationClock.Default;

        Assert.Equal(1, clock.DayOfMonth(0));
        Assert.Equal(1, clock.DayOfMonth(clock.TicksPerDay - 1));
        Assert.Equal(2, clock.DayOfMonth(clock.TicksPerDay));
        Assert.Equal(2, clock.DayOfMonth(clock.TicksPerDay * 2 - 1));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void TheLastTickOfAMonthIsTheLastDayAndTheNextMonthRestartsAtOne()
    {
        var clock = SimulationClock.Default;

        // Last tick of the month is still the last day (day 30), never day 31 or day 0.
        Assert.Equal(clock.DaysPerMonth, clock.DayOfMonth(clock.TicksPerMonth - 1));
        Assert.Equal(clock.DaysPerMonth, clock.DayOfMonth(clock.TicksPerDay * clock.DaysPerMonth - 1));

        // The first tick of the next month is day 1 again, in month 1.
        Assert.Equal(1, clock.DayOfMonth(clock.TicksPerMonth));
        Assert.Equal(1, clock.MonthOfYear(clock.TicksPerMonth));
        Assert.Equal(2, clock.DayOfMonth(clock.TicksPerMonth + clock.TicksPerDay));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void TheDayAgreesWithTheMonthAndYearAcrossAYearBoundary()
    {
        var clock = SimulationClock.Default;

        // Every day of every month of a year names itself, and its month, consistently.
        for (var month = 0; month < 12; month++)
        {
            for (var day = 1; day <= clock.DaysPerMonth; day++)
            {
                var tick = month * (long)clock.TicksPerMonth + (day - 1L) * clock.TicksPerDay;

                Assert.Equal(day, clock.DayOfMonth(tick));
                Assert.Equal(month, clock.MonthOfYear(tick));
                Assert.Equal(clock.StartingYear, clock.YearOf(tick));
            }
        }

        // The year rolls over at midnight after the last day: the day is 1, not 31/0, in the new year.
        Assert.Equal(clock.DaysPerMonth, clock.DayOfMonth(clock.TicksPerYear - 1));
        Assert.Equal(11, clock.MonthOfYear(clock.TicksPerYear - 1));
        Assert.Equal(clock.StartingYear, clock.YearOf(clock.TicksPerYear - 1));

        Assert.Equal(1, clock.DayOfMonth(clock.TicksPerYear));
        Assert.Equal(0, clock.MonthOfYear(clock.TicksPerYear));
        Assert.Equal(clock.StartingYear + 1, clock.YearOf(clock.TicksPerYear));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void TheDayFollowsAConfiguredCalendarAndNotAMonthOfThirtyDays()
    {
        // A 28-day month proves the arithmetic reads the options: nothing here knows about 30.
        var clock = new SimulationClock(new SimulationClockOptions
        {
            TicksPerMonth = 268_800,
            TicksPerPayCycle = 806_400,
            TicksPerYear = 3_225_600,
            DaysPerMonth = 28
        });

        Assert.Equal(9_600, clock.TicksPerDay);
        Assert.Equal(28, clock.DayOfMonth(clock.TicksPerMonth - 1));
        Assert.Equal(1, clock.DayOfMonth(clock.TicksPerMonth));
        Assert.Equal(3, clock.DayOfMonth(clock.TicksPerDay * 2));
    }
}
