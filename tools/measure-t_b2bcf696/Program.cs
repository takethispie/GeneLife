using System.Diagnostics;
using Arch.Core;
using Genelife;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Gen;
using Genelife.Map;

// Diagnostic harness for card t_b2bcf696.
//
// Question: the API reports "0 genoses" and GET /api/data returns genoses=0, employees=0,
// while the loop's own [metrics] line reports entities=11359. Decide whether that is
//   (a) genuine extinction (the metric's `entities` counts the whole Arch world, not genoses),
//   (b) a read path serving zeros over a non-empty population, or
//   (c) a persistence regression.
//
// It drives the REAL engine (default rescale clock) from a fresh world, stepping sim time and
// printing, at every sample:
//   tick            engine.CurrentTick
//   living          Economy.Life.Index.TotalLiving   (what BuildLifecycleSummary.TotalGenoses reads)
//   worldSize       engine.World.Size                (what the [metrics] `entities=` reads)
//   genosSaveQuery  WithAll<GenName,Needs,CurrentAction,NetworkId>   (what WorldSaveService.Build counts)
//   genosLiveQuery  WithAll<Lifecycle,Alive>.WithNone<Dead>          (what BuildLifecycleStatus counts)
//   companies       WithAll<CompanyName,NetworkId>
//   lifecycle summary fields from engine.BuildLifecycleSummary()
// and it captures the engine's own [metrics] lines so the churn_per_min behaviour over the
// same run can be read directly.
//
//   dotnet run -c Release --project tools/measure-t_b2bcf696
//   dotnet run -c Release --project tools/measure-t_b2bcf696 -- 300 1 2.0

var popArg = int.TryParse(args.ElementAtOrDefault(0), out var p) && p > 0 ? p : 300;
var seedVal = int.TryParse(args.ElementAtOrDefault(1), out var sv) ? sv : 1;
var maxTicks = long.TryParse(args.ElementAtOrDefault(2), out var mt) && mt > 0 ? mt : 1_728_000L;
var oldClock = args.Any(a => a == "old");

var engine = new SimulationEngine { MapOptions = MapOptions.Scaffold, RandomSeed = seedVal };
if (oldClock)
    engine.ClockOptions = new SimulationClockOptions { TicksPerMonth = 100, TicksPerPayCycle = 300, TicksPerYear = 1_200, DaysPerMonth = 5 };
engine.Initialize();
engine.GeneratePopulation(popArg, seedVal);

var clock = engine.Clock;
var ticksPerMonth = (long)clock.TicksPerMonth;

Console.WriteLine("=== t_b2bcf696 — 0-genos read diagnosis ===");
Console.WriteLine($"config: MapOptions.Scaffold (256x256), population={popArg}, seed={seedVal}, " +
    $"clock month={ticksPerMonth:N0} year={(long)clock.TicksPerYear:N0} ticks " +
    $"({(oldClock ? "OLD pre-rescale" : "default rescale")}), maxTicks={maxTicks:N0}");
Console.WriteLine($"initial: living={engine.Economy!.Life.Index.TotalLiving}  world.Size={engine.World!.Size}");
Console.WriteLine();

// Capture the engine's own [metrics] lines; print progress to the real console.
var realOut = Console.Out;
var metricLines = new List<string>();
var metricsLog = Environment.GetEnvironmentVariable("METRICS_LOG");
var metricsFile = string.IsNullOrEmpty(metricsLog) ? null : new StreamWriter(metricsLog) { AutoFlush = true };
var capture = new CapturingWriter(realOut, metricLines, metricsFile);
Console.SetOut(capture);

static int Count(World w, QueryDescription q)
{
    var n = 0;
    w.Query(in q, (Entity _) => n++);
    return n;
}

var step = Math.Max(Math.Max(1, ticksPerMonth / 4), maxTicks / 40); // ~4 samples/month, capped at 40 rows
long lastSize = engine.World!.Size;
var minLiving = int.MaxValue;
var minSize = lastSize;

realOut.WriteLine("  tick            living  worldSize  genosSaveQ  genosSnapQ  genosLiveQ  companies  avgAge  medAge  avgHealth  dSize");
for (var t = 0L; ; t += step)
{
    var w = engine.World!;
    var life = engine.BuildLifecycleSummary();
    var size = w.Size;
    var living = engine.Economy!.Life.Index.TotalLiving;
    if (living < minLiving) minLiving = living;
    if (size < minSize) minSize = size;
    var saveQ = Count(w, new QueryDescription().WithAll<GenName, Needs, CurrentAction, NetworkId>());
    var snapQ = Count(w, new QueryDescription().WithAll<GenName, Needs, CurrentAction>());
    var liveQ = Count(w, new QueryDescription().WithAll<Genelife.Components.Life.Lifecycle, Alive>().WithNone<Dead>());
    var compQ = Count(w, new QueryDescription().WithAll<CompanyName, NetworkId>());
    realOut.WriteLine(string.Format(System.Globalization.CultureInfo.InvariantCulture,
        "  {0,14:N0}  {1,7}  {2,9}  {3,10}  {4,10}  {5,10}  {6,9}  {7,6:F2}  {8,6:F2}  {9,9:F2}  {10,6}",
        t, living, size, saveQ, snapQ, liveQ, compQ,
        (double)life.AverageAge, (double)life.MedianAge, (double)life.AverageHealth, size - lastSize));
    lastSize = size;

    if (t >= maxTicks || living == 0)
        break;

    var end = Math.Min(t + step, maxTicks);
    for (var i = t; i < end; i++) engine.Tick(1f / 20f);
}

capture.FlushBuffer();
Console.SetOut(realOut);

var churnLines = metricLines.Where(l => !l.Contains("churn_per_min=+0/-0")).ToList();
realOut.WriteLine();
realOut.WriteLine($"--- final: living(min observed)={minLiving}, world.Size={engine.World!.Size} (min {minSize}) ---");
realOut.WriteLine($"--- [metrics] lines captured: {metricLines.Count}, of which non-zero churn: {churnLines.Count} ---");
realOut.WriteLine("--- up to 4 non-zero-churn lines ---");
foreach (var line in churnLines.Take(4))
    realOut.WriteLine(line);
realOut.WriteLine("--- last 3 [metrics] lines ---");
foreach (var line in metricLines.TakeLast(3))
    realOut.WriteLine(line);

engine.Shutdown();

sealed class CapturingWriter : TextWriter
{
    private readonly TextWriter inner;
    private readonly List<string> lines;
    private readonly StreamWriter? file;
    private readonly System.Text.StringBuilder buffer = new();

    public CapturingWriter(TextWriter inner, List<string> lines, StreamWriter? file)
    {
        this.inner = inner;
        this.lines = lines;
        this.file = file;
    }

    public override System.Text.Encoding Encoding => inner.Encoding;

    public override void Write(char value)
    {
        if (value == '\n')
        {
            var line = buffer.ToString().TrimEnd('\r');
            buffer.Clear();
            if (line.StartsWith("[metrics]"))
            {
                lines.Add(line);
                file?.WriteLine(line);
            }
            else
            {
                inner.WriteLine(line);
            }
        }
        else
        {
            buffer.Append(value);
        }
    }

    public override void Write(string? value) => value?.ToList().ForEach(Write);

    public void FlushBuffer()
    {
        if (buffer.Length > 0)
        {
            var line = buffer.ToString();
            buffer.Clear();
            inner.WriteLine(line);
        }
    }
}
