using System.Diagnostics;

namespace Genelife.Application.Systems;

/// <summary>
/// Explicit, ordered registry of simulation systems. Registration is the single
/// place a system is wired in; duplicate orders or names are rejected so the
/// execution order stays deterministic.
/// </summary>
/// <remarks>
/// With <c>spreadPeriodicCadence</c> the periodic systems (cadence interval &gt;= the
/// configured minimum) are phase-spread across a shared window instead of all firing
/// on the same boundary tick. Before the spread, one tick per month carried every
/// monthly pass and one tick per pay cycle carried the pay-cycle passes on top of the
/// monthly ones, so the worst tick was the sum of every pass while the mean stayed
/// flat and hid it (a periodic pass is 1 tick in 100 — the mean is exactly the metric
/// that cannot see it). The spread assigns each periodic system a phase inside the
/// window, in <see cref="ISimulationSystem.Order"/> sequence, so the passes land on
/// different ticks and every cross-class chain keeps its order (the monthly
/// relationship exposure still precedes the pay-cycle attraction; Payroll still
/// precedes ConsumerSpending still precedes Rent, the income-before-spend ordering the
/// purchase gate depends on). A system still sees the logical boundary tick
/// (<c>context.Tick - offset</c>), so tick-derived work is unchanged; only the physical
/// tick it runs on moves.
/// </remarks>
public sealed class SystemRegistry
{
    private readonly List<ISimulationSystem> systems = new();
    private readonly HashSet<ISimulationSystem> pinned = new();
    private readonly int samplingInterval;
    private readonly bool spreadPeriodicCadence;
    private readonly int spreadMinInterval;
    private readonly int spreadWindow;
    private List<(ISimulationSystem System, Cadence Cadence)> schedule = new();
    private bool scheduleDirty = true;

    public SystemRegistry(
        int samplingInterval = 1,
        bool spreadPeriodicCadence = false,
        int spreadMinInterval = 1,
        int spreadWindow = 20)
    {
        if (samplingInterval <= 0)
            throw new ArgumentOutOfRangeException(nameof(samplingInterval));

        this.samplingInterval = samplingInterval;
        this.spreadPeriodicCadence = spreadPeriodicCadence;
        this.spreadMinInterval = spreadMinInterval;
        this.spreadWindow = Math.Max(1, spreadWindow);
    }

    public IReadOnlyList<ISimulationSystem> Systems => systems;

    /// <summary>
    /// The effective cadence of every registered system after the phase spread. A
    /// periodic pass can run on a different physical tick than its declared
    /// boundary; this is where that assignment is observable, and it is what the
    /// "no two heavy passes share a tick" guard asserts against.
    /// </summary>
    public IReadOnlyList<(string Name, Cadence Cadence)> Schedule
    {
        get
        {
            EnsureSchedule();
            return schedule.Select(entry => (entry.System.Name, entry.Cadence)).ToList();
        }
    }

    public void Register(ISimulationSystem system) => Register(system, spread: true);

    /// <summary>
    /// Registers a system. <paramref name="spread"/> false PINS the system to its
    /// declared boundary tick — use it for a periodic pass that a more frequent
    /// system consumes within the same cycle, where moving the pass would lose the
    /// race (the player-lifecycle pass must run before the every-tick death
    /// processor destroys the dead genos it inspects).
    /// </summary>
    public void Register(ISimulationSystem system, bool spread)
    {
        ArgumentNullException.ThrowIfNull(system);

        if (systems.Any(existing => existing.Order == system.Order))
        {
            throw new InvalidOperationException(
                $"System order {system.Order} is already registered ({system.Name}).");
        }

        if (systems.Any(existing => string.Equals(existing.Name, system.Name, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException($"System '{system.Name}' is already registered.");
        }

        var index = systems.FindIndex(existing => existing.Order > system.Order);
        if (index < 0)
            systems.Add(system);
        else
            systems.Insert(index, system);

        if (!spread)
            pinned.Add(system);

        scheduleDirty = true;
    }

    /// <summary>
    /// Runs every system whose cadence matches the current tick and returns the
    /// number of systems that ran. Timing and allocation are measured here so
    /// production and tests share one scheduling implementation.
    /// </summary>
    public int Update(in SimulationContext context, Action<SystemRunResult>? onSystemRun = null)
    {
        EnsureSchedule();

        var ran = 0;
        var sampleTick = samplingInterval <= 1 || context.Tick % samplingInterval == 0;

        foreach (var entry in schedule)
        {
            var system = entry.System;
            var cadence = entry.Cadence;
            if (!cadence.ShouldRun(context.Tick))
                continue;

            // Periodic systems run rarely, so always time them; sampling only
            // trims the instrumentation cost of the every-tick passes.
            var measure = onSystemRun is not null && (sampleTick || cadence.Interval > 1);

            // A staggered system runs later than its base boundary, but it sees
            // the logical boundary tick. That keeps tick-derived work (RNG
            // streams, due dates, event timestamps) identical to the
            // unstaggered schedule while spreading the actual work.
            var systemContext = cadence.Offset == 0
                ? context
                : new SimulationContext(context.Tick - cadence.Offset, context.DeltaTime, context.Clock);

            if (!measure)
            {
                system.Update(in systemContext);
                ran++;
                continue;
            }

            var allocatedStart = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            system.Update(in systemContext);
            ran++;

            if (onSystemRun is not null)
            {
                var elapsed = Stopwatch.GetElapsedTime(start).TotalMilliseconds;
                var allocated = Math.Max(0, GC.GetAllocatedBytesForCurrentThread() - allocatedStart);
                onSystemRun(new SystemRunResult(system.Name, elapsed, allocated));
            }
        }

        return ran;
    }

    /// <summary>
    /// Assigns each periodic system a phase inside one shared window, in
    /// <see cref="ISimulationSystem.Order"/> sequence. Every chain keeps its order
    /// because the phase is monotonic in Order, whatever the interval: the monthly
    /// relationship exposure still runs before the pay-cycle attraction, and Payroll
    /// still runs before ConsumerSpending before Rent. Phases collide when there are
    /// more systems than window ticks, which is harmless — same-phase systems run on
    /// the same tick in Order sequence, exactly as before the spread.
    /// </summary>
    private void EnsureSchedule()
    {
        if (!scheduleDirty)
            return;

        var bySystem = new Dictionary<ISimulationSystem, Cadence>();

        if (spreadPeriodicCadence)
        {
            // One shared phase window, ordered by Order, so every cross-class chain
            // keeps its order: the relationship exposure (monthly) still precedes the
            // pay-cycle attraction, and Payroll (500) still precedes ConsumerSpending
            // (506) still precedes Rent (511) — the income-before-spend ordering the
            // purchase gate depends on. A longer interval does NOT push a class later,
            // because Payroll and ConsumerSpending live in different classes.
            var spread = systems
                .Where(system => system.Cadence.Interval >= spreadMinInterval && !pinned.Contains(system))
                .OrderBy(system => system.Order)
                .ToList();
            var window = spread.Count == 0
                ? 0
                : Math.Min(spread.Min(system => system.Cadence.Interval), spreadWindow);
            for (var i = 0; i < spread.Count; i++)
            {
                var declared = spread[i].Cadence;
                var phase = spread.Count <= 1 ? 0 : (int)((long)i * window / spread.Count);
                bySystem[spread[i]] = new Cadence(declared.Interval, declared.Offset + phase);
            }
        }

        schedule = systems
            .Select(system => (system, bySystem.TryGetValue(system, out var cadence) ? cadence : system.Cadence))
            .ToList();
        scheduleDirty = false;
    }
}

public readonly record struct SystemRunResult(string Name, double Milliseconds, long AllocatedBytes);
