using System.Diagnostics;
using System.Globalization;
using Genelife;
using Genelife.Api.Services;
using Genelife.Map;

// ─────────────────────────────────────────────────────────────────────────────
// Measurement harness for card t_3712a6be — halve the product world extent.
//
// The PO's motivation is "32000 tiles is too much" and the documented cost is
// memory (SnapshotMigrations.cs:245 calls the 32000² tile array ~1 GB). This
// harness drives the REAL engine (no API, no Marten, no Postgres) at a chosen
// extent with a fixed population and seed, and measures the three quantities the
// card asks for — with the SAME code, only the extent changing, so the pair of
// runs IS the before/after:
//
//   peak memory for the world   (working set + managed heap, after map gen and
//                                after population)
//   world creation wall time    (map generation, population generation)
//   steady-state tick cost      (p50/p95 + alloc/tick, from the production
//                                metrics window over a warmup+measured run)
//
//   MEASURE_EXTENT=32000 dotnet run -c Release --project tools/measure-t_3712a6be
//   MEASURE_EXTENT=16000 dotnet run -c Release --project tools/measure-t_3712a6be
//
// Env: MEASURE_EXTENT (32000), MEASURE_POP (5000), MEASURE_SEED (20261129),
//      MEASURE_WARMUP (1100), MEASURE_TICKS (1400).
// ─────────────────────────────────────────────────────────────────────────────

var extent = EnvInt("MEASURE_EXTENT", 32000);
var population = EnvInt("MEASURE_POP", 5000);
var seed = EnvInt("MEASURE_SEED", 20261129);
var warmup = EnvInt("MEASURE_WARMUP", 1100);
var ticks = EnvInt("MEASURE_TICKS", 1400);
const float Delta = 1f / 20f;

var process = Process.GetCurrentProcess();
long Ws() { process.Refresh(); return process.WorkingSet64 / 1048576; }
long Heap() { GC.Collect(); GC.WaitForPendingFinalizers(); GC.Collect(); return GC.GetTotalMemory(true) / 1048576; }

Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"harness t_3712a6be · extent={extent}x{extent} population={population} seed={seed} " +
    $"area={(long)extent * extent:N0} tiles · warmup={warmup} measured={ticks}"));

var wsBaseline = Ws();
var heapBaseline = Heap();
Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"baseline: workingSet={wsBaseline} MB managedHeap={heapBaseline} MB"));

var engine = new SimulationEngine
{
    MapOptions = new MapOptions { Seed = seed, Width = extent, Height = extent },
    RandomSeed = seed,
    SnapshotsEnabled = true,   // production setting
    AsyncSnapshots = false     // snapshot build stays on the tick budget (worst case)
};

var swMap = Stopwatch.StartNew();
engine.Initialize();               // generates the map
swMap.Stop();
var wsAfterMap = Ws();
var heapAfterMap = Heap();

var swPop = Stopwatch.StartNew();
engine.GeneratePopulation(population, seed);
swPop.Stop();
var wsAfterPop = Ws();
var heapAfterPop = Heap();

var genoses = engine.World!.CountEntities(in new Arch.Core.QueryDescription().WithAll<Genelife.Components.Gen.GenName>());
Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"map generation : {swMap.Elapsed.TotalMilliseconds:F0} ms  (+{wsAfterMap - wsBaseline} MB ws, +{heapAfterMap - heapBaseline} MB heap)"));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"population gen : {swPop.Elapsed.TotalMilliseconds:F0} ms  (+{wsAfterPop - wsAfterMap} MB ws, +{heapAfterPop - heapAfterMap} MB heap)"));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"world created  : {swMap.Elapsed.TotalMilliseconds + swPop.Elapsed.TotalMilliseconds:F0} ms  " +
    $"(total {wsAfterPop - wsBaseline} MB ws, {heapAfterPop - heapBaseline} MB heap) genoses={genoses}"));

// Steady state: warm past the transients, then measure the production metrics window.
for (var i = 0; i < warmup; i++)
    engine.Tick(Delta);

var allocStart = GC.GetAllocatedBytesForCurrentThread();
var sw = Stopwatch.StartNew();
for (var i = 0; i < ticks; i++)
    engine.Tick(Delta);
sw.Stop();
var allocPerTick = (GC.GetAllocatedBytesForCurrentThread() - allocStart) / (double)ticks;

var snap = engine.GetMetricsSnapshot();
Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"steady state   : p50={snap.P50TickMilliseconds:F2} ms p95={snap.P95TickMilliseconds:F2} ms " +
    $"p99={snap.P99TickMilliseconds:F2} ms avg={snap.AverageTickMilliseconds:F2} ms max={snap.MaxTickMilliseconds:F2} ms"));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"                 alloc/tick={allocPerTick:F0} B ({allocPerTick / 1024.0:F1} KB) " +
    $"wall={sw.Elapsed.TotalSeconds:F1}s for {ticks} ticks entities={snap.EntityCount}"));
Console.WriteLine(string.Create(CultureInfo.InvariantCulture,
    $"peak workingSet={Ws()} MB managedHeap={GC.GetTotalMemory(false) / 1048576} MB"));

static int EnvInt(string name, int fallback)
{
    var value = Environment.GetEnvironmentVariable(name);
    return int.TryParse(value, out var parsed) && parsed > 0 ? parsed : fallback;
}
