using Genelife;

namespace Genelife.UnitTests;

/// <summary>
/// The clock scale for the FAST test tier.
///
/// The production calendar is 2,880x larger than the pre-rescale one: at the loop's
/// fixed 20 ticks/s a month is 288,000 ticks and a year 3,456,000 (a day is 8 real
/// minutes). A multi-year engine guardrail at that scale needs tens of millions of
/// ticks per test, which is not a fast tier — and the simulation's per-tick systems
/// (needs decay, consumption) are real-time, so the pre-rescale tick budget is the
/// configuration those guardrails were calibrated against.
///
/// The fast tier therefore drives the SAME dynamics at the pre-rescale scale
/// (100 / 300 / 1,200). The production calendar is exercised by the measurement
/// harness (tools/measure-tc5705f3a) and the Release performance tier.
/// </summary>
public static class TestClock
{
    /// <summary>Pre-rescale calendar: a month every 100 ticks, a year every 1,200.</summary>
    public static SimulationClockOptions Fast() => new()
    {
        TicksPerMonth = 100,
        TicksPerPayCycle = 300,
        TicksPerYear = 1_200,
        // A day must divide the month; 25 days/month gives a 4-tick day.
        DaysPerMonth = 25
    };
}
