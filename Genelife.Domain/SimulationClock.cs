using System.Globalization;
using System.Text.RegularExpressions;

namespace Genelife;

/// <summary>
/// Configures the simulation calendar. At the loop's fixed 20 ticks/s, one
/// in-game day is 480 s = 9,600 ticks, so a month is 288,000 ticks, a pay cycle
/// (one quarter) is 864,000 ticks and a year is 3,456,000 ticks. Bound from the
/// <c>Simulation:Clock</c> configuration section so the pace is adjustable
/// without a rebuild.
/// </summary>
public sealed class SimulationClockOptions
{
    public int TicksPerMonth { get; set; } = 288_000;
    public int TicksPerPayCycle { get; set; } = 864_000;
    public int TicksPerYear { get; set; } = 3_456_000;

    /// <summary>
    /// In-game days in a month. Fixes the day length as
    /// <c>TicksPerMonth / DaysPerMonth</c> (30 days/month -> 9,600 ticks/day at
    /// the default month) so the venue day and the calendar can never drift.
    /// </summary>
    public int DaysPerMonth { get; set; } = 30;

    /// <summary>
    /// The loop's real-time tick rate. This is the base that sub-day
    /// (anti-spam, pacing) durations resolve against, NOT the calendar: a
    /// rescale of the calendar must not change a 250 ms cooldown. Mirrors
    /// <c>SimulationLoop.TicksPerSecond</c>.
    /// </summary>
    public int TicksPerSecond { get; set; } = 20;

    public int StartingYear { get; set; } = 0;

    public void Validate()
    {
        if (TicksPerMonth <= 0 || TicksPerPayCycle <= 0 || TicksPerYear <= 0)
            throw new InvalidOperationException("Simulation clock intervals must be positive.");

        if (TicksPerMonth > TicksPerPayCycle || TicksPerPayCycle > TicksPerYear)
            throw new InvalidOperationException(
                "Simulation clock intervals must satisfy month <= pay cycle <= year.");

        if (TicksPerPayCycle % TicksPerMonth != 0)
            throw new InvalidOperationException("TicksPerPayCycle must be a multiple of TicksPerMonth.");

        if (TicksPerYear % TicksPerPayCycle != 0)
            throw new InvalidOperationException("TicksPerYear must be a multiple of TicksPerPayCycle.");

        if (DaysPerMonth < 1)
            throw new InvalidOperationException("DaysPerMonth must be positive.");

        if (TicksPerMonth % DaysPerMonth != 0)
            throw new InvalidOperationException("TicksPerMonth must be a multiple of DaysPerMonth.");

        if (TicksPerSecond < 1)
            throw new InvalidOperationException("TicksPerSecond must be positive.");
    }
}

/// <summary>
/// Single source of truth for month, pay-cycle and year boundaries. Systems use
/// this instead of hard-coded boundary constants.
///
/// It is also the duration vocabulary: durations are expressed in the units they
/// mean (<see cref="TicksInDays"/>, <see cref="TicksInMonths"/>,
/// <see cref="TicksInYears"/>, <see cref="TicksInHours"/>,
/// <see cref="TicksInSeconds"/>, <see cref="DayFraction"/>) so a pacing change
/// stretches them with the clock instead of silently changing what a raw tick
/// literal means.
/// </summary>
public sealed class SimulationClock
{
    public static readonly SimulationClock Default = new(new SimulationClockOptions());

    public SimulationClock(SimulationClockOptions options)
    {
        options.Validate();
        TicksPerMonth = options.TicksPerMonth;
        TicksPerPayCycle = options.TicksPerPayCycle;
        TicksPerYear = options.TicksPerYear;
        DaysPerMonth = options.DaysPerMonth;
        TicksPerDay = options.TicksPerMonth / options.DaysPerMonth;
        TicksPerSecond = options.TicksPerSecond;
        StartingYear = options.StartingYear;
    }

    public int TicksPerMonth { get; }
    public int TicksPerPayCycle { get; }
    public int TicksPerYear { get; }
    public int DaysPerMonth { get; }

    /// <summary>The in-game day length, derived from the calendar (not a second time base).</summary>
    public int TicksPerDay { get; }

    /// <summary>The real-time tick rate sub-day durations resolve against.</summary>
    public int TicksPerSecond { get; }

    public int StartingYear { get; }

    public bool IsMonthBoundary(long tick) => tick > 0 && tick % TicksPerMonth == 0;
    public bool IsPayCycleBoundary(long tick) => tick > 0 && tick % TicksPerPayCycle == 0;
    public bool IsYearBoundary(long tick) => tick > 0 && tick % TicksPerYear == 0;

    public int MonthOfYear(long tick) => (int)((tick / TicksPerMonth) % 12);
    public int YearOf(long tick) => StartingYear + (int)(tick / TicksPerYear);
    public long TickInYear(long tick) => tick % TicksPerYear;

    /// <summary>
    /// The in-game day of the month, 1..<see cref="DaysPerMonth"/>. Derived from
    /// <see cref="TicksPerDay"/> inside the current month, so the calendar's day
    /// and the venue day are one arithmetic — a caller never restates a day length
    /// (or a month's 30 days) of its own.
    /// </summary>
    public int DayOfMonth(long tick) => (int)((tick % TicksPerMonth) / TicksPerDay) + 1;

    public long NextMonthBoundary(long tick) =>
        ((tick / TicksPerMonth) + 1) * TicksPerMonth;

    public long NextPayCycleBoundary(long tick) =>
        ((tick / TicksPerPayCycle) + 1) * TicksPerPayCycle;

    public long NextYearBoundary(long tick) =>
        ((tick / TicksPerYear) + 1) * TicksPerYear;

    // ---- Duration vocabulary -------------------------------------------------

    /// <summary>A whole number of in-game days, in ticks.</summary>
    public int TicksInDays(int days) => days * TicksPerDay;

    /// <summary>A whole number of in-game months, in ticks.</summary>
    public int TicksInMonths(int months) => months * TicksPerMonth;

    /// <summary>A whole number of in-game years, in ticks.</summary>
    public int TicksInYears(int years) => years * TicksPerYear;

    /// <summary>A number of in-game hours, in ticks (within-day positions, shifts).</summary>
    public int TicksInHours(double hours) => (int)Math.Round(hours * TicksPerDay / 24.0);

    /// <summary>
    /// A position within the in-game day, expressed as a fraction of the day
    /// (0.0 = midnight, 0.5 = noon). The counterpart of
    /// <see cref="TicksInHours"/> for computed positions.
    /// </summary>
    public int DayFraction(double fraction) => (int)Math.Round(fraction * TicksPerDay);

    /// <summary>
    /// A number of REAL seconds, in ticks. Real-time durations (anti-spam
    /// cooldowns, pacing) resolve against the loop's tick rate, not the calendar,
    /// so a calendar rescale never changes them.
    /// </summary>
    public long TicksInSeconds(double seconds) => (long)Math.Round(seconds * TicksPerSecond);

    /// <summary>
    /// Resolves a human-readable duration against the clock. Calendar units
    /// (<c>day(s)</c>, <c>month(s)</c>, <c>year(s)</c>) stretch with the calendar;
    /// real-time units (<c>ms</c>, <c>s</c>, <c>min</c>, <c>h</c>) are fixed by the
    /// tick rate. This is the one place config values become ticks.
    /// </summary>
    public long ParseDuration(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new FormatException("Duration cannot be empty.");

        var match = DurationPattern.Match(value.Trim());
        if (!match.Success)
            throw new FormatException(
                $"'{value}' is not a duration. Use days/months/years (calendar) or ms/s/min/h (real time).");

        var amount = double.Parse(match.Groups["n"].Value, CultureInfo.InvariantCulture);
        var unit = match.Groups["u"].Value.ToLowerInvariant();

        return unit switch
        {
            "ms" or "millisecond" or "milliseconds" => TicksInSeconds(amount / 1000.0),
            "s" or "sec" or "secs" or "second" or "seconds" => TicksInSeconds(amount),
            "min" or "mins" or "minute" or "minutes" => TicksInSeconds(amount * 60.0),
            "h" or "hr" or "hrs" or "hour" or "hours" => TicksInHours(amount),
            "day" or "days" => (long)Math.Round(amount * TicksPerDay),
            "month" or "months" => (long)Math.Round(amount * TicksPerMonth),
            "year" or "years" => (long)Math.Round(amount * TicksPerYear),
            _ => throw new FormatException($"Unknown duration unit '{unit}'.")
        };
    }

    /// <summary>
    /// Resolves a time of day ("07:00", "22:00") to a tick-of-day position within
    /// <see cref="TicksPerDay"/>.
    /// </summary>
    public int ParseTimeOfDay(string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new FormatException("Time of day cannot be empty.");

        var match = TimeOfDayPattern.Match(value.Trim());
        if (!match.Success)
            throw new FormatException($"'{value}' is not a time of day. Use HH:mm.");

        var hours = int.Parse(match.Groups["h"].Value, CultureInfo.InvariantCulture);
        var minutes = int.Parse(match.Groups["m"].Value, CultureInfo.InvariantCulture);
        if (hours is < 0 or > 23 || minutes is < 0 or > 59)
            throw new FormatException($"'{value}' is not a valid time of day.");

        return DayFraction((hours * 60 + minutes) / (24.0 * 60.0));
    }

    private static readonly Regex DurationPattern = new(
        @"^(?<n>\d+(?:\.\d+)?)\s*(?<u>milliseconds?|ms|seconds?|secs?|s|minutes?|mins?|min|hours?|hrs?|h|days?|months?|years?)$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex TimeOfDayPattern = new(
        @"^(?<h>\d{1,2}):(?<m>\d{2})$",
        RegexOptions.Compiled);
}
