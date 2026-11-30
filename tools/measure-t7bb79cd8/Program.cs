using System.Diagnostics;
using System.Globalization;
using Arch.Core;
using Genelife;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Gen;
using Genelife.Map;

// ─────────────────────────────────────────────────────────────────────────────
// Measurement harness for card t_7bb79cd8 — the month-boundary pass.
//
// The card's before-numbers were taken from a live server at the Y0M1 -> Y0M2
// crossing with the production scope: 32000x32000 world, ~4,890 genoses, 24,700
// entities, top=[ConsumerSpending=88.33ms/5,074,672B,
//                RelationshipExposure=21.48ms/2,479,184B,
//                UtilityConsumption=14.50ms/1,865,632B],
// worst tick 134.49ms against the 50ms budget.
//
// This harness drives the REAL engine (no API, no Marten, no Postgres) with the
// same extent, population and seed, fast-forwards to the first month boundary
// and attributes every tick in the boundary window to its systems by diffing
// two Metrics snapshots around each tick.
//
//   dotnet run -c Release --project tools/measure-t7bb79cd8 -- probe 3000
//   dotnet run -c Release --project tools/measure-t7bb79cd8 -- boundary
//   MEASURE_FAST=1 dotnet run -c Release --project tools/measure-t7bb79cd8 -- boundary
//   MEASURE_POP=4890 MEASURE_WINDOW=40 ... boundary
//
// Env: MEASURE_POP (4890), MEASURE_SEED (20261129), MEASURE_FAST (0),
//      MEASURE_WINDOW (40), MEASURE_PROBE_TICKS (3000),
//      MEASURE_SYNC_SNAPSHOTS (0).
//
// Snapshots default to the PRODUCTION setting (async: SimulationLoop sets
// engine.AsyncSnapshots = true, so the snapshot build is off the tick thread).
// MEASURE_SYNC_SNAPSHOTS=1 puts it back on the tick thread - the worst case the
// release harness uses - and inflates the boundary ticks by 1-29 ms.
// ─────────────────────────────────────────────────────────────────────────────

var mode = args.Length > 0 ? args[0] : "boundary";
var population = EnvInt("MEASURE_POP", 4890);
var seed = EnvInt("MEASURE_SEED", 20261129);
var fast = Environment.GetEnvironmentVariable("MEASURE_FAST") == "1";
var window = EnvInt("MEASURE_WINDOW", 40);
const float Delta = 1f / 20f;
var asyncSnapshots = Environment.GetEnvironmentVariable("MEASURE_SYNC_SNAPSHOTS") != "1";

Console.WriteLine($"harness t_7bb79cd8 · extent=32000x32000 seed={seed} population={population} " +
    $"clock={(fast ? "fast(100/300/1200)" : "production(288000/864000/3456000)")}");

SimulationEngine Build()
{
    var engine = new SimulationEngine
    {
        MapOptions = MapOptions.Default, // 32000 x 32000 product extent
        RandomSeed = seed,
        SnapshotsEnabled = true,         // production setting
        AsyncSnapshots = asyncSnapshots   // production: SimulationLoop sets this true
    };
    if (fast)
        engine.ClockOptions = new SimulationClockOptions { TicksPerMonth = 100, TicksPerPayCycle = 300, TicksPerYear = 1_200, DaysPerMonth = 25 };
    engine.Initialize();
    engine.GeneratePopulation(population, seed);
    return engine;
}

using var engine = Build();
var clock = engine.Economy!.Clock;
var tpm = clock.TicksPerMonth;
var tpc = clock.TicksPerPayCycle;

Console.WriteLine($"world: entities={engine.World!.Size} genoses={CountGenoses(engine)} companies={CountCompanies(engine)} " +
    $"tpm={tpm} tpc={tpc}");
Console.WriteLine("schedule (interval>1):");
foreach (var entry in engine.SystemCadence.Where(e => e.Cadence.Interval > 1).OrderBy(e => e.Cadence.Interval).ThenBy(e => e.Name))
    Console.WriteLine($"    {entry.Name,-26} interval={entry.Cadence.Interval,-10} phase={entry.Cadence.Offset}");
Console.WriteLine();

if (mode == "probe")
{
    var n = args.Length > 1 && int.TryParse(args[1], out var parsed) ? parsed : EnvInt("MEASURE_PROBE_TICKS", 3000);
    var sw = Stopwatch.StartNew();
    for (var i = 0; i < n; i++)
        engine.Tick(Delta);
    sw.Stop();
    var snap = engine.GetMetricsSnapshot();
    Console.WriteLine($"probe: {n:N0} ticks in {sw.Elapsed.TotalSeconds:F2}s = {sw.Elapsed.TotalSeconds / n * 1000:F2} ms/tick " +
        $"(p50={snap.P50TickMilliseconds:F2} p95={snap.P95TickMilliseconds:F2} max={snap.MaxTickMilliseconds:F2} " +
        $"alloc/tick={snap.AllocatedBytesPerTick:F0}B entities={snap.EntityCount})");
    Console.WriteLine($"=> a full month ({tpm:N0} ticks) costs about {sw.Elapsed.TotalSeconds / n * tpm / 60.0:F1} min of CPU");
    return;
}

// ── boundary attribution ─────────────────────────────────────────────────────
var boundary = (long)tpm;
var start = boundary - 2;
Console.WriteLine($"--- fast-forwarding to tick {start:N0} (month boundary is {boundary:N0}) ---");
var ff = Stopwatch.StartNew();
for (var t = 0L; t < start; t++)
    engine.Tick(Delta);
ff.Stop();
Console.WriteLine($"fast-forward: {start:N0} ticks in {ff.Elapsed.TotalSeconds:F1}s = {ff.Elapsed.TotalSeconds / start * 1000:F2} ms/tick avg; " +
    $"genoses now={CountGenoses(engine)} entities={engine.World!.Size}");

var prev = engine.GetMetricsSnapshot();
var worstMs = 0.0;
var worstTick = 0L;
var totalMs = 0.0;
var overruns = 0;
var tickRows = new List<(long Tick, double Ms, string Top)>();

for (var t = start; t <= boundary + window; t++)
{
    engine.Tick(Delta);
    var ms = engine.LastTickMilliseconds;
    var now = engine.GetMetricsSnapshot();
    var diff = Diff(prev, now);
    prev = now;

    totalMs += ms;
    if (ms > worstMs) { worstMs = ms; worstTick = engine.CurrentTick; }
    if (ms > 50.0) overruns++;

    var top = string.Join(", ", diff
        .Where(d => d.Ms >= 0.05)
        .OrderByDescending(d => d.Ms)
        .Take(5)
        .Select(d => string.Create(CultureInfo.InvariantCulture,
            $"{d.Name}={d.Ms:F2}ms/{d.Alloc:N0}B")));

    tickRows.Add((engine.CurrentTick, ms, top));
}

foreach (var row in tickRows)
{
    var mark = row.Ms > 50.0 ? "  <== OVER BUDGET" : row.Ms > 10.0 ? "  <-" : "";
    Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
        $"    tick {row.Tick,10:N0}  {row.Ms,8:F2}ms{mark}  {row.Top}"));
}

Console.WriteLine();
Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"boundary window: ticks {start:N0}..{boundary + window:N0} n={tickRows.Count} mean={totalMs / tickRows.Count:F2}ms " +
    $"max={worstMs:F2}ms at tick {worstTick:N0} overruns(>50ms)={overruns}"));

var peak = tickRows.OrderByDescending(r => r.Ms).First();
Console.WriteLine($"worst single tick: {peak.Ms:F2}ms at tick {peak.Tick:N0}");

return;

List<(string Name, double Ms, long Alloc)> Diff(MetricsSnapshot before, MetricsSnapshot after)
{
    var result = new List<(string, double, long)>();
    var beforeByName = before.Systems.ToDictionary(s => s.Name, s => s);
    foreach (var s in after.Systems)
    {
        beforeByName.TryGetValue(s.Name, out var b);
        var calls = s.Calls - (b?.Calls ?? 0);
        if (calls <= 0) continue;
        var ms = s.TotalMilliseconds - (b?.TotalMilliseconds ?? 0);
        var alloc = s.AllocatedBytes - (b?.AllocatedBytes ?? 0);
        result.Add((s.Name, ms, alloc));
    }
    return result;
}

long CountGenoses(SimulationEngine e)
{
    var query = new QueryDescription().WithAll<GenName>().WithNone<Dead>();
    return e.World!.CountEntities(in query);
}

long CountCompanies(SimulationEngine e)
{
    var query = new QueryDescription().WithAll<CompanyName>();
    return e.World!.CountEntities(in query);
}

static int EnvInt(string name, int fallback)
{
    var value = Environment.GetEnvironmentVariable(name);
    return int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;
}
