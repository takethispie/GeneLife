namespace Genelife.UnitTests;

/// <summary>
/// The clock scale for the FAST test tier.
///
/// <para>The production calendar is 2,880× larger than the pre-rescale one: at the loop's fixed 20 ticks/s a
/// month is 288,000 ticks and a year 3,456,000 (a day is 8 real minutes). A multi-year engine guardrail at
/// that scale needs tens of millions of ticks per test, which is not a fast tier — and the simulation's
/// per-tick systems (needs decay, consumption) are real-time, so a compressed tick budget is the
/// configuration those guardrails were calibrated against.</para>
///
/// <para><b>The rule a compressed clock must keep (GLF-67): <c>TicksPerDay</c> must be at least as long as
/// the longest real-time action the systems drive, or once-per-day invariants silently become
/// once-per-N-days invariants.</b> The shift is 75 ticks (<c>TicksInSeconds(3.75)</c> at 20 ticks/s); the
/// pre-rescale clock gave a <b>4-tick day</b>, so a paid shift spanned <b>≈19 in-game days</b> and the
/// once-per-day wage paid once per 19 days — incomes collapsed and a distribution guardrail read 0.91 on a
/// world that was really reporting a clock mismatch. At this scale a day is <b>100 ticks</b> (a shift is
/// 75 %, comfortably inside the day), a month 3,000 and a year 36,000: still ~96× faster than production and
/// able to contain the actions it drives.</para>
/// </summary>
public static class TestClock
{
    /// <summary>
    /// Compressed calendar that still contains a shift: day 100 ticks (> 75-tick shift), month 3,000,
    /// pay cycle 9,000, year 36,000.
    /// </summary>
    public static SimulationClockOptions Fast() => new()
    {
        TicksPerMonth = 3_000,
        TicksPerPayCycle = 9_000,
        TicksPerYear = 36_000,
        // A day must divide the month; 30 days/month gives a 100-tick day.
        DaysPerMonth = 30
    };
}
