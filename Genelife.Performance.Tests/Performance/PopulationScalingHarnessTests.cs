using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using Genelife.Api.Services;
using Genelife.Map;
using Microsoft.Extensions.Hosting;

namespace Genelife.UnitTests.Performance;

/// <summary>
/// Real-population scaling harness.
///
/// Unlike <see cref="LoadHarness"/>, the world here is populated by the production
/// generator (<see cref="SimulationEngine.GeneratePopulation"/>) rather than the
/// hand-built <see cref="GenosFixture"/>. That matters: the fixture creates genoses
/// with no <c>NetworkId</c> or <c>Wallet</c>, so the monthly systems that dominate
/// allocation in a real run — <c>RelationshipExposure</c> (needs Traits/NetworkId)
/// and <c>ConsumerSpending</c> (needs GenName/Wallet) — never execute there.
///
/// Population is the only variable. Map extent, seed, snapshot mode, warmup and the
/// measured tick count are fixed, so a measured difference is a population effect.
/// Tick durations are timed on the ticking thread and allocation is the managed
/// delta for that thread, exactly as the production loop records them; a tick that
/// exceeds the 20 Hz budget (50 ms) is counted as an overrun.
///
/// The harness also ATTRIBUTES the worst ticks to their cadence. A per-tick cost
/// shows up on every tick; a periodic pass shows up as a spike on one residue class
/// (the month boundary, the pay-cycle boundary). Because the population-scaling
/// question and the "which pass is the spike" question are different, the report
/// carries both the per-system worst cost and the boundary-vs-other split.
/// </summary>
[Trait("Category", "Performance")]
public class PopulationScalingHarnessTests
{
    private const float DeltaTime = 1f / 20f; // 20 Hz fixed step
    private const double BudgetMs = 1000.0 / 20.0; // 50 ms
    private const int Seed = 20261129;

    private static int WarmupTicks => EnvInt("GENELIFE_SCALING_WARMUP", 1100);
    private static int MeasuredTicks => EnvInt("GENELIFE_SCALING_TICKS", 1400);

    [Theory]
    [InlineData(1000)]
    [InlineData(2000)]
    [InlineData(3000)]
    [InlineData(4000)]
    [InlineData(5000)]
    [InlineData(8000)]
    public void RealPopulation_Scaling(int population)
    {
        using var engine = new SimulationEngine
        {
            MapOptions = MapOptions.Default, // the product extent
            RandomSeed = Seed,
            SnapshotsEnabled = true,   // "snapshots ON"
            AsyncSnapshots = false     // snapshot build stays on the tick budget (worst case)
        };

        engine.Initialize();
        engine.GeneratePopulation(population, Seed);

        // Warm up past the transients (first month boundaries, relationship pass).
        for (var i = 0; i < WarmupTicks; i++)
            engine.Tick(DeltaTime);

        var overruns = 0;
        var maxMs = 0.0;
        var slowTicks = 0;
        var series = new (long Tick, double Ms)[MeasuredTicks];

        var allocStart = GC.GetAllocatedBytesForCurrentThread();
        var gc0Start = GC.CollectionCount(0);
        var gc1Start = GC.CollectionCount(1);
        var gc2Start = GC.CollectionCount(2);
        var wall = Stopwatch.StartNew();

        for (var i = 0; i < MeasuredTicks; i++)
        {
            engine.Tick(DeltaTime);
            var ms = engine.LastTickMilliseconds;
            series[i] = (engine.CurrentTick, ms);
            if (ms > BudgetMs) overruns++;
            if (ms > 10.0) slowTicks++;
            if (ms > maxMs) maxMs = ms;
        }

        wall.Stop();
        var allocatedBytesPerTick = (GC.GetAllocatedBytesForCurrentThread() - allocStart) / (double)MeasuredTicks;
        var minutes = Math.Max(wall.Elapsed.TotalMinutes, 1e-6);
        var gc0PerMinute = (GC.CollectionCount(0) - gc0Start) / minutes;
        var gc1PerMinute = (GC.CollectionCount(1) - gc1Start) / minutes;
        var gc2PerMinute = (GC.CollectionCount(2) - gc2Start) / minutes;

        var snapshot = engine.GetMetricsSnapshot();
        var top = snapshot.Systems
            .OrderByDescending(s => s.AverageAllocatedBytes)
            .Take(8)
            .ToList();
        var byMax = snapshot.Systems
            .OrderByDescending(s => s.MaxMilliseconds)
            .Take(12)
            .ToList();
        var all = snapshot.Systems
            .OrderByDescending(s => s.AverageMilliseconds)
            .ToList();

        // Cadence attribution: if the cost is a periodic pass rather than per-agent
        // work, the worst ticks land on one residue class (the month / pay-cycle
        // boundary). This is exactly what a mean hides.
        var clock = engine.Economy!.Clock;
        var tpm = clock.TicksPerMonth;
        var tpc = clock.TicksPerPayCycle;
        var worst = series.OrderByDescending(s => s.Ms).First();
        var monthBoundary = series.Where(s => s.Tick % tpm == 0).Select(s => s.Ms).ToList();
        var payBoundary = series.Where(s => s.Tick % tpc == 0).Select(s => s.Ms).ToList();
        var other = series.Where(s => s.Tick % tpm != 0).Select(s => s.Ms).ToList();

        var report = new
        {
            population,
            config = new
            {
                map = $"{MapOptions.Default.Width}x{MapOptions.Default.Height}",
                seed = Seed,
                snapshots = "on",
                asyncSnapshots = false,
                hz = 20,
                warmupTicks = WarmupTicks,
                measuredTicks = MeasuredTicks
            },
            results = new
            {
                meanTickMs = snapshot.AverageTickMilliseconds,
                p50TickMs = snapshot.P50TickMilliseconds,
                p95TickMs = snapshot.P95TickMilliseconds,
                p99TickMs = snapshot.P99TickMilliseconds,
                maxTickMs = maxMs,
                overruns,
                overrunPct = 100.0 * overruns / MeasuredTicks,
                ticksOver10ms = slowTicks,
                allocatedBytesPerTick,
                gen0PerMinute = gc0PerMinute,
                gen1PerMinute = gc1PerMinute,
                gen2PerMinute = gc2PerMinute,
                entities = snapshot.EntityCount
            },
            cadence = new
            {
                ticksPerMonth = tpm,
                ticksPerPayCycle = tpc,
                worstTick = worst.Tick,
                worstMs = worst.Ms,
                worstModMonth = worst.Tick % tpm,
                worstModPayCycle = worst.Tick % tpc,
                monthBoundaryTicks = monthBoundary.Count,
                monthBoundaryMeanMs = Mean(monthBoundary),
                monthBoundaryMaxMs = Max(monthBoundary),
                payCycleBoundaryMeanMs = Mean(payBoundary),
                payCycleBoundaryMaxMs = Max(payBoundary),
                otherTicks = other.Count,
                otherMeanMs = Mean(other),
                otherMaxMs = Max(other)
            },
            topByAllocation = top.Select(Project),
            topByMaxMs = byMax.Select(Project),
            allSystems = all.Select(Project),
            // Every periodic pass and WHEN it runs. A spike is read off the schedule
            // (which pass lands on which tick) instead of discovered from a trace.
            periodicPasses = engine.SystemCadence
                .Where(entry => entry.Cadence.Interval > 1)
                .OrderBy(entry => entry.Cadence.Interval)
                .ThenBy(entry => entry.Name)
                .Select(entry => new
                {
                    name = entry.Name,
                    intervalTicks = entry.Cadence.Interval,
                    phase = entry.Cadence.Offset
                })
        };

        var line = string.Create(CultureInfo.InvariantCulture,
            $"[scaling] pop={population} mean={snapshot.AverageTickMilliseconds:F2}ms " +
            $"p50={snapshot.P50TickMilliseconds:F2} p95={snapshot.P95TickMilliseconds:F2} " +
            $"p99={snapshot.P99TickMilliseconds:F2} max={maxMs:F2} " +
            $"overruns={overruns}/{MeasuredTicks} alloc/tick={allocatedBytesPerTick:F0}B " +
            $"gc/min={gc0PerMinute:F0}/{gc1PerMinute:F0}/{gc2PerMinute:F0} " +
            $"entities={snapshot.EntityCount}");
        Console.WriteLine(line);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[cadence] pop={population} worstTick={worst.Tick} worstMs={worst.Ms:F2} " +
            $"(tick%{tpm}={worst.Tick % tpm}, tick%{tpc}={worst.Tick % tpc}) " +
            $"monthBoundary n={monthBoundary.Count} mean={Mean(monthBoundary):F2} max={Max(monthBoundary):F2} " +
            $"payBoundary n={payBoundary.Count} mean={Mean(payBoundary):F2} max={Max(payBoundary):F2} " +
            $"other n={other.Count} mean={Mean(other):F2} max={Max(other):F2}"));

        foreach (var s in all)
        {
            Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
                $"    sysmax {s.Name,-24} calls={s.Calls,-6} avgMs={s.AverageMilliseconds,8:F2} maxMs={s.MaxMilliseconds,8:F2} " +
                $"avgAlloc={s.AverageAllocatedBytes / 1024.0,10:F1}KB totalAlloc={s.AllocatedBytes / 1048576.0,9:F1}MB"));
        }

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions { WriteIndented = true });
        var dir = Path.Combine(AppContext.BaseDirectory, "scaling-reports");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, $"scaling-{population}.json"), json);
    }

    /// <summary>
    /// Drives the production fixed-step loop (<see cref="SimulationLoop"/>, 20 Hz,
    /// snapshots on their own consumer thread) for a bounded wall-clock window so
    /// the loop's own overrun and dropped-tick counters — the quantities the card
    /// asks for — are measured rather than inferred.
    /// </summary>
    [Fact]
    public async Task RealPopulation_RealtimeLoop_5000()
    {
        var seconds = EnvInt("GENELIFE_REALTIME_SECONDS", 30);
        var population = EnvInt("GENELIFE_REALTIME_POP", 5000);

        using var engine = new SimulationEngine
        {
            MapOptions = MapOptions.Default,
            RandomSeed = Seed,
            SnapshotsEnabled = true
        };
        engine.Initialize();
        engine.GeneratePopulation(population, Seed);

        for (var i = 0; i < 200; i++)
            engine.Tick(DeltaTime);

        var loop = new SimulationLoop(engine, null);
        using var cts = new CancellationTokenSource();
        await loop.StartAsync(cts.Token);
        await Task.Delay(TimeSpan.FromSeconds(seconds));
        cts.Cancel();
        await loop.StopAsync(CancellationToken.None);

        Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
            $"[realtime] pop={population} ticks={loop.TickCount} " +
            $"rate={loop.EffectiveTickRatePerSecond():F2}/s overruns={loop.OverrunCount} " +
            $"dropped={loop.DroppedTicks} budget={loop.TickBudgetMilliseconds:F1}ms entities={engine.World?.Size ?? 0}"));
    }

    private static object Project(SystemMetric s) => new
    {
        name = s.Name,
        calls = s.Calls,
        averageMs = s.AverageMilliseconds,
        maxMs = s.MaxMilliseconds,
        totalAllocatedMB = s.AllocatedBytes / 1048576.0,
        averageAllocatedKB = s.AverageAllocatedBytes / 1024.0
    };

    private static double Mean(List<double> values) => values.Count == 0 ? 0 : values.Average();

    private static double Max(List<double> values) => values.Count == 0 ? 0 : values.Max();

    private static int EnvInt(string name, int fallback)
    {
        var value = Environment.GetEnvironmentVariable(name);
        return int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;
    }
}
