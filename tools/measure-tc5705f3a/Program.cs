using System.Diagnostics;
using Genelife;
using Genelife.Api.Services;
using Genelife.Family;
using Genelife.Map;
using Genelife.Social;
using Genelife.Values;

// Measurement harness for card t_c5705f3a — the calendar rescale.
//
// PO ruling: 1 in-game day = 8 real minutes, 1 in-game year = 48 real hours.
// At the loop's fixed 20 ticks/s that is:
//     1 day   = 480 s x 20 =      9,600 ticks
//     1 month = 30 d              288,000 ticks
//     pay cycle = 3 months        864,000 ticks
//     1 year  = 360 d           3,456,000 ticks
//
// It reports two things:
//   clock   — drives the REAL SimulationLoop for a measured interval and reports
//             the observed ticks/s, then the real seconds one in-game day / year
//             take at that rate (the acceptance's "watch the clock advance").
//   metrics — runs the engine full-speed for N ticks and reports ticks/s,
//             p50/p95/p99 ms/tick and alloc/tick (the acceptance's re-measurement).
//
//   dotnet run -c Release --project tools/measure-tc5705f3a
//   dotnet run -c Release --project tools/measure-tc5705f3a -- clock 60
//   dotnet run -c Release --project tools/measure-tc5705f3a -- metrics 200000

var args2 = args.ToArray();
var mode = args2.FirstOrDefault(a => a is "clock" or "metrics" or "diag") ?? "both";

SimulationEngine NewEngine()
{
    var engine = new SimulationEngine { MapOptions = MapOptions.Scaffold, RandomSeed = 1 };
    engine.Initialize();
    engine.GeneratePopulation(200, 1);
    return engine;
}

var clock = SimulationClock.Default;
var venue = new VenueOptions();
var ticksPerDay = venue.TicksPerDay;
var ticksPerSecond = SimulationLoop.TicksPerSecond;

Console.WriteLine("=== t_c5705f3a — calendar rescale measurement harness ===");
Console.WriteLine($"{Environment.MachineName}  {Environment.OSVersion}  .NET {Environment.Version}  {System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture}");
Console.WriteLine("clock (SimulationClockOptions defaults): " +
    $"month={clock.TicksPerMonth:N0}  payCycle={clock.TicksPerPayCycle:N0}  year={clock.TicksPerYear:N0}");
Console.WriteLine($"loop rate: {ticksPerSecond} ticks/s (SimulationLoop.TicksPerSecond, UNCHANGED)");
Console.WriteLine($"day: {ticksPerDay:N0} ticks (VenueOptions.TicksPerDay) " +
    $"-> {ticksPerDay / (double)ticksPerSecond:F0}s real");
Console.WriteLine();

if (mode is "clock" or "both")
{
    var seconds = int.TryParse(args2.ElementAtOrDefault(1), out var s) && s > 0 ? s : 120;
    using var engine = NewEngine();
    using var loop = new SimulationLoop(engine, logger: null);
    using var cts = new CancellationTokenSource();

    await loop.StartAsync(cts.Token);
    var startTick = engine.CurrentTick;
    var sw = Stopwatch.StartNew();
    await Task.Delay(TimeSpan.FromSeconds(seconds), CancellationToken.None);
    sw.Stop();
    await loop.StopAsync(cts.Token);

    var ticks = engine.CurrentTick - startTick;
    var rate = ticks / sw.Elapsed.TotalSeconds;
    var secondsPerDay = ticksPerDay / rate;
    var secondsPerYear = clock.TicksPerYear / rate;

    Console.WriteLine("--- clock (paced SimulationLoop) ---");
    Console.WriteLine($"sample: {startTick:N0} -> {engine.CurrentTick:N0} ticks in {sw.Elapsed.TotalSeconds:F2}s");
    Console.WriteLine($"observed rate: {rate:F3} ticks/s (loop.TickCount/elapsed = {loop.EffectiveTickRatePerSecond():F3})");
    Console.WriteLine($"=> 1 in-game day  = {ticksPerDay:N0} ticks = {secondsPerDay:F1}s real  ({secondsPerDay / 60.0:F2} min)");
    Console.WriteLine($"=> 1 in-game year = {clock.TicksPerYear:N0} ticks = {secondsPerYear / 3600.0:F2}h real");
    Console.WriteLine();
}

if (mode is "metrics" or "both")
{
    var n = int.TryParse(args2.ElementAtOrDefault(1), out var v) && v > 0 ? v : 200_000;
    using var engine = NewEngine();
    // Warm up so the first-tick JIT/alloc cost does not dominate.
    var warmupSw = Stopwatch.StartNew();
    for (var i = 0; i < 2_000; i++) engine.Tick(1f / 20f);
    warmupSw.Stop();
    var warmupS = warmupSw.Elapsed.TotalSeconds;

    var originalOut = Console.Out;
    Console.SetOut(TextWriter.Null); // silence the engine's per-250-tick [metrics] line
    var before = GC.GetTotalAllocatedBytes(precise: true);
    var sw = Stopwatch.StartNew();
    for (var i = 0; i < n; i++) engine.Tick(1f / 20f);
    sw.Stop();
    var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
    Console.SetOut(originalOut);

    var snapshot = engine.GetMetricsSnapshot();
    Console.WriteLine("--- tick metrics (full-speed, no pacing) ---");
    Console.WriteLine($"config: Release, MapOptions.Scaffold, 200 genoses, {n:N0} ticks");
    Console.WriteLine($"ticks/s: {n / sw.Elapsed.TotalSeconds:F0}  ({n:N0} ticks in {sw.Elapsed.TotalSeconds:F2}s, warm-up {warmupS:F2}s)");
    Console.WriteLine($"tick_ms: p50={snapshot.P50TickMilliseconds:F3} p95={snapshot.P95TickMilliseconds:F3} " +
        $"p99={snapshot.P99TickMilliseconds:F3} avg={snapshot.AverageTickMilliseconds:F3} max={snapshot.MaxTickMilliseconds:F3}");
    Console.WriteLine($"alloc/tick: engine={snapshot.AllocatedBytesPerTick:F0} B  " +
        $"(process GC delta {allocated / (double)n:F0} B/tick, entities={snapshot.EntityCount})");
    Console.WriteLine();
}

if (mode is "diag")
{
    var years = double.TryParse(args2.ElementAtOrDefault(1), out var y) && y > 0 ? y : 2.0;
    var useOld = args2.ElementAtOrDefault(2) == "old";
    using var engine = new SimulationEngine { MapOptions = MapOptions.Scaffold, RandomSeed = 1 };
    if (useOld)
        engine.ClockOptions = new SimulationClockOptions { TicksPerMonth = 100, TicksPerPayCycle = 300, TicksPerYear = 1_200 };
    engine.Initialize(
        relationshipOptions: new RelationshipOptions { SeedPartnershipShare = 0.7m },
        reproductionOptions: new ReproductionOptions
        {
            MonthlyConceptionChance = 0.1m,
            MonthlyLossChance = 0m,
            PregnancyMonths = 3,
            MonthlyPrenatalCareCost = Money.FromUnits(10m)
        });
    engine.ExecuteWithWorld(world =>
    {
        var generator = new PopulationGenerator(
            world, engine.NetworkIds, engine.Economy!, engine.EmploymentIndex!,
            relationshipIndex: engine.Relationships,
            relationshipService: engine.RelationshipService!,
            relationshipOptions: engine.RelationshipOptions);
        generator.Generate(80, seed: 21);
        return 0;
    });

    var perYear = (long)engine.Economy!.Clock.TicksPerYear;
    var total = (long)(years * perYear);
    var step = Math.Max(1, perYear / 8);
    Console.WriteLine($"--- diag: seeded 80 genoses, year={perYear:N0} ticks, horizon={years} years ---");

    var original = Console.Out;
    for (var t = 0L; ; t += step)
    {
        Console.SetOut(original);
        Console.WriteLine($"  t={t,14:N0}  living={engine.Economy.Life.Index.TotalLiving,5}  " +
            $"children={engine.BuildChildren().Count,4}  pregnancies={engine.BuildPregnancies().Count,3}");
        if (t >= total) break;
        Console.SetOut(TextWriter.Null);
        var end = Math.Min(t + step, total);
        for (var i = t; i < end; i++) engine.Tick(1f / 20f);
    }
    Console.SetOut(original);
}
