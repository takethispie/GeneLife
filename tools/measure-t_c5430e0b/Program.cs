using System.Text.Json;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Map;

// ─────────────────────────────────────────────────────────────────────────────
// Measurement harness for card t_c5430e0b — the day-ribbon schedule read model
// (GDD ch.07 §7.4 item 4; ch.08 §8.5(4)). It drives the REAL engine (no API, no
// Marten, no Postgres) and reports, per lane, how many blocks the schedule carries
// and which of the three states are reachable in ONE world.
//
// Project measurement rule: every figure states its harness, world extent, seed and
// population. Default here: extent 1024, seed 20261129, population 200, 300 ticks.
//
//   dotnet run -c Release --project tools/measure-t_c5430e0b
//
// Exits non-zero if the acceptance invariants do not hold.
// ─────────────────────────────────────────────────────────────────────────────

var seed = 20261129;
var extent = 1024;
var population = 200;
var ticks = 300L;
var knownStates = new[] { ScheduleStates.Committed, ScheduleStates.Scheduled, ScheduleStates.Recorded };

Console.WriteLine($"harness t_c5430e0b · extent={extent}x{extent} seed={seed} population={population} ticks={ticks}");

var first = RunWorld(seed, extent, population, ticks);
Report("run#1", first);
var second = RunWorld(seed, extent, population, ticks);
Report("run#2", second);

// ── 1. The three lanes carry DATA (not the no-source state) on a running world ──
Require(first.CommittedCount > 0, "committed lane must carry data on a running world");
Require(first.ScheduledCount > 0, "scheduled lane must carry data on a running world");
Require(first.RecordedCount > 0, "recorded lane must carry data on a running world");

// ── 2. Committed, scheduled and recorded are ALL reachable in one world ─────────
var present = first.Committed.Concat(first.Scheduled).Concat(first.Recorded)
    .Select(b => b.State).Distinct(StringComparer.Ordinal).ToHashSet(StringComparer.Ordinal);
foreach (var state in knownStates)
    Require(present.Contains(state), $"state '{state}' must be reachable in one world");
Console.WriteLine($"states reachable in one world: {string.Join(", ", present.OrderBy(s => s, StringComparer.Ordinal))}");

// ── 3. No fourth state exists anywhere in the path ─────────────────────────────
foreach (var block in first.Committed.Concat(first.Scheduled).Concat(first.Recorded))
    Require(block.State is ScheduleStates.Committed or ScheduleStates.Scheduled or ScheduleStates.Recorded,
        $"no fourth state allowed, saw '{block.State}'");

// ── 4. asOfTick / window consistency ──────────────────────────────────────────
Require(first.ToTick - first.FromTick == first.TicksPerDay, "the window is exactly one day long");
Require(first.AsOfTick >= first.FromTick && first.AsOfTick < first.ToTick, "asOfTick lies in the window");

// ── 5. Determinism: same seed -> same schedule for the same window ────────────
var json = new JsonSerializerOptions { WriteIndented = false };
var a = JsonSerializer.Serialize(first, json);
var b = JsonSerializer.Serialize(second, json);
Require(a == b, "same seed must produce the same schedule for the same window");
Console.WriteLine($"determinism: run#1 and run#2 serialize identically ({a.Length} chars)");

// ── 6. The empty case stays reachable: a world with nothing scheduled ──────────
var empty = RunEmptyWorld();
Require(empty.IsEmpty, "a world with no venues, no actions and no events must yield three empty lanes");
Console.WriteLine($"empty world: committed={empty.CommittedCount} scheduled={empty.ScheduledCount} " +
                  $"recorded={empty.RecordedCount} IsEmpty={empty.IsEmpty}");

Console.WriteLine("SCHEDULE HARNESS PASS");
return 0;

static ScheduleStatus RunWorld(int seed, int extent, int population, long ticks)
{
    using var engine = new SimulationEngine(eventConsumerProbe: new AlwaysOnProbe())
    {
        MapOptions = new MapOptions { MapId = "world", Version = 1, Seed = seed, Width = extent, Height = extent, TileSize = 1f },
        RandomSeed = seed,
        SnapshotsEnabled = false
    };
    engine.Initialize();
    engine.GeneratePopulation(population, seed);
    for (var t = 0L; t < ticks; t++)
        engine.Tick(1f);
    return engine.GetWorldData().Schedule!;
}

static ScheduleStatus RunEmptyWorld()
{
    using var engine = new SimulationEngine(eventConsumerProbe: new AlwaysOnProbe())
    {
        MapOptions = new MapOptions { MapId = "world", Version = 1, Seed = 7, Width = 256, Height = 256, TileSize = 1f },
        RandomSeed = 7,
        SnapshotsEnabled = false
    };
    engine.Initialize();
    return engine.GetWorldData().Schedule!;
}

static void Report(string label, ScheduleStatus s)
{
    Console.WriteLine();
    Console.WriteLine($"[{label}] asOfTick={s.AsOfTick} window=[{s.FromTick},{s.ToTick}) ticksPerDay={s.TicksPerDay}");
    Console.WriteLine($"  committed: {s.CommittedCount}");
    foreach (var b in s.Committed) Console.WriteLine($"      {b.State,-9} {b.Code,-24} fact={b.Fact,-8} since={b.SinceTick}");
    Console.WriteLine($"  scheduled: {s.ScheduledCount}");
    foreach (var b in s.Scheduled) Console.WriteLine($"      {b.State,-9} {b.Code,-24} fact={b.Fact,-8} since={b.SinceTick}");
    Console.WriteLine($"  recorded: {s.RecordedCount}");
    foreach (var b in s.Recorded) Console.WriteLine($"      {b.State,-9} {b.Code,-24} fact={b.Fact,-8} since={b.SinceTick}");
}

static void Require(bool ok, string message)
{
    if (!ok)
    {
        Console.Error.WriteLine($"FAIL: {message}");
        Environment.Exit(1);
    }
}

internal sealed class AlwaysOnProbe : IEventConsumerProbe
{
    public bool HasConsumer => true;
}
