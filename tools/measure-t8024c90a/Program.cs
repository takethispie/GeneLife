using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Genelife.Api.DTOs;
using Genelife.Map;

static ulong Mix64(ulong z)
{
    unchecked
    {
        z += 0x9E3779B97F4A7C15UL;
        z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
        z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
        return z ^ (z >> 31);
    }
}
static double Noise01(int x, int y, int seed)
{
    var h = unchecked((ulong)(uint)x * 0x9E3779B97F4A7C15UL ^ (ulong)(uint)y * 0xC2B2AE3D27D4EB4FUL ^ (ulong)(uint)seed * 0x165667B19E3779F9UL);
    h = Mix64(h);
    return (h >> 11) * (1.0 / 9007199254740992.0);
}
static int FloorDiv(int v, int m) { var q = v / m; if (v % m != 0 && (v < 0) != (m < 0)) q--; return q; }


// Measurement harness for card t_8024c90a — the §2 and §8 measurements required
// before any road-network change may land (docs/research/road-network-zoning.md §8).
//
// Scope note (project measurement rule): every figure below states its harness,
// world extent and generator config. This card changes ZONING only — the terrain
// (the tile predicate) is untouched — so the §8-1/§8-2 wire + overview numbers
// are the *baseline the road card must beat*, and §2 is quantified against an
// irregular probe (a diagonal boulevard lattice) standing in for the road card's
// yet-to-exist tiered network.

var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var generator = new MapGenerator();

static long Ws()
{
    var p = Process.GetCurrentProcess();
    p.Refresh();
    return p.WorkingSet64;
}

static string Mb(long b) => $"{b / 1024.0 / 1024.0:F1} MB";

static int Mod(int v, int m) { var r = v % m; return r < 0 ? r + m : r; }

// -- RLE exactly as SimulationEngine.BuildMapTileRuns (per row, chunk-local) ------
static List<MapTileRun> Rle(Func<int, int, TileFlags> flagsAt, int minX, int minY, int maxX, int maxY)
{
    var runs = new List<MapTileRun>(Math.Max(1, maxY - minY + 1));
    for (var y = minY; y <= maxY; y++)
    {
        var runStart = minX;
        var runFlags = flagsAt(runStart, y);
        for (var x = minX + 1; x <= maxX; x++)
        {
            var f = flagsAt(x, y);
            if (f == runFlags) continue;
            runs.Add(new MapTileRun { X = runStart - minX, Y = y - minY, Length = x - runStart, Flags = runFlags.ToString() });
            runStart = x; runFlags = f;
        }
        runs.Add(new MapTileRun { X = runStart - minX, Y = y - minY, Length = maxX - runStart + 1, Flags = runFlags.ToString() });
    }
    return runs;
}

static long JsonBytes(List<MapTileRun> runs, JsonSerializerOptions o) =>
    Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(runs, o));

Console.WriteLine("=== t_8024c90a measurement harness ===");

if (args.Contains("rolls"))
{
    var seed = 4;
    var mm = new MapGenerator().Generate(new MapOptions { Seed = seed, Width = 128, Height = 128 });
    var bb = mm.Options.Bounds;
    var cX = (bb.MinX + bb.MaxX) / 2.0;
    var cY = (bb.MinY + bb.MaxY) / 2.0;
    var hw = bb.Width / 2.0;
    var hh = bb.Height / 2.0;
    foreach (var lot in mm.Lots)
    {
        var cx = (lot.Bounds.MinX + lot.Bounds.MaxX) / 2;
        var cy = (lot.Bounds.MinY + lot.Bounds.MaxY) / 2;
        var district = (int)(Noise01(FloorDiv(cx, 1024), FloorDiv(cy, 1024), seed) * 100);
        var lr = (int)(Noise01(cx, cy, seed ^ 0x5F5F5F5F) * 100);
        var nx = (cx - cX) / hw; var ny = (cy - cY) / hh;
        var d = Math.Sqrt(nx * nx + ny * ny);
        Console.WriteLine($"lot {lot.Id.Value,2} ({cx,4},{cy,4}) d={d:F3} district={district,2} lot={lr,2} roll={(lr + district) % 100,2} zone={lot.Zone}");
    }
    return;
}

if (args.Contains("sweep"))
{
    using var engine = new Genelife.Api.Services.SimulationEngine();
    var failures = 0;
    for (var seed = 1; seed <= 80; seed++)
    {
        engine.MapOptions = new MapOptions { MapId = "world", Version = 1, Seed = seed, Width = 128, Height = 128, TileSize = 1f };
        engine.RandomSeed = seed;
        try
        {
            engine.Initialize();
            engine.GeneratePopulation(40, seed, null, null);
            engine.MapContext!.Map.Placements.Count.ToString();
        }
        catch (Exception ex)
        {
            failures++;
            Console.WriteLine($"seed {seed}: FAIL {ex.Message}");
        }
        engine.Shutdown();
    }
    Console.WriteLine($"sweep 128² pop 40: {failures}/80 seeds failed");
    return;
}

if (args.Contains("pop"))
{
    using var engine = new Genelife.Api.Services.SimulationEngine();
    foreach (var (seed, pop) in new[] { (4, 40), (5, 20), (9, 30) })
    {
        engine.MapOptions = new MapOptions { MapId = "world", Version = 1, Seed = seed, Width = 128, Height = 128, TileSize = 1f };
        engine.RandomSeed = seed;
        try
        {
            engine.Initialize();
            var m = engine.MapContext!.Map.Layout!;
            var zones = Enum.GetValues<MapZone>().ToDictionary(z => z, _ => 0);
            foreach (var lot in m.Lots) zones[lot.Zone]++;
            Console.WriteLine($"seed {seed}: {m.Lots.Count} lots — " + string.Join(" ", zones.Where(k => k.Value > 0).Select(k => $"{k.Key}={k.Value}")));
            engine.GeneratePopulation(pop, seed, null, null);
            var placed = engine.MapContext!.Map.Placements;
            Console.WriteLine($"seed {seed} pop {pop}: OK, placements={placed.Count}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"seed {seed} pop {pop}: FAIL {ex.Message}");
            Console.WriteLine($"    placements so far: {engine.MapContext!.Map.Placements.Count}");
            foreach (var p in engine.MapContext!.Map.Placements.Values)
                Console.WriteLine($"      {p.Kind} @ ({p.Anchor.X},{p.Anchor.Y})");
            var map = engine.MapContext!.Map;
            var fp = new Footprint(6, 5);
            foreach (var lot in map.Layout!.Lots)
            {
                var anchor = new TileCoord(lot.Bounds.MinX, lot.Bounds.MinY);
                var err = map.CanPlace(BuildingKind.Civic, fp, anchor, "Central", out _, out var msg);
                Console.WriteLine($"    lot {lot.Id.Value} {lot.Bounds} zone={lot.Zone} reserved={lot.IsReserved} CanPlace(Civic 6x5)={err} {msg}");
            }
        }
        engine.Shutdown();
    }
    return;
}

if (args.Contains("probe128"))
{
    foreach (var seed in new[] { 4, 5, 9, 2, 3 })
    {
        var m = new MapGenerator().Generate(new MapOptions { Seed = seed, Width = 128, Height = 128 });
        var counts = Enum.GetValues<MapZone>().ToDictionary(z => z, _ => 0);
        foreach (var lot in m.Lots) counts[lot.Zone]++;
        var summary = string.Join(" ", counts.Where(kv => kv.Value > 0).Select(kv => $"{kv.Key}={kv.Value}"));
        Console.WriteLine($"seed {seed}: lots={m.Lots.Count}  {summary}");
    }
    return;
}

Console.WriteLine($"machine: {Environment.MachineName}  {Environment.OSVersion}  .NET {Environment.Version}");
Console.WriteLine();

// =================================================================================
// §8-5  generation time and memory at the product extent (32000x32000, defaults)
// =================================================================================
Console.WriteLine("## §8-5 Generation time & memory — 32000x32000, MapOptions.Default (seed 1), MapGenerationOptions.Default (RoadSpacing 24)");
Console.WriteLine($"baseline working set: {Mb(Ws())}");
var gcBefore = GC.GetTotalMemory(true);
var sw = Stopwatch.StartNew();
var big = generator.Generate(new MapOptions());
sw.Stop();
var gcAfter = GC.GetTotalMemory(false);
Console.WriteLine($"  Generate(): {sw.ElapsedMilliseconds} ms; lots={big.Lots.Count:N0}; spawns={big.SpawnPoints.Count}");
Console.WriteLine($"  managed heap delta (lots + zone state): {Mb(gcAfter - gcBefore)}; working set {Mb(Ws())}");
Console.WriteLine($"  canonical signature (32000², seed 1): {big.CanonicalSignature}");
Console.WriteLine();

// =================================================================================
// Signature before/after — the pinned spec values
// =================================================================================
Console.WriteLine("## Signature (SpecHash source = GeneratedMap.CanonicalSignature)");
var sig256 = generator.Generate(new MapOptions { Width = 256, Height = 256 }, MapGenerationOptions.Default).CanonicalSignature;
Console.WriteLine($"  256x256 defaults : {sig256}");
Console.WriteLine($"  32000x32000 dflt : {big.CanonicalSignature}");
Console.WriteLine("  (before this card, on develop: 256x256 defaults = 1E01F9C486DB58E5AEA992EFDDF7A70AE0FDDA65D92D6AFFC7AD72A4BEC43FE8, GeneratorVersion 4)");
Console.WriteLine();

// =================================================================================
// §8-4  cross-run determinism (two independent generators, same spec)
// =================================================================================
Console.WriteLine("## §8-4 Cross-run agreement — two independent MapGenerator instances, seed 1, 512²");
var a = generator.Generate(new MapOptions { Seed = 1, Width = 512, Height = 512 });
var b = new MapGenerator().Generate(new MapOptions { Seed = 1, Width = 512, Height = 512 });
var sigEqual = a.CanonicalSignature == b.CanonicalSignature;
var chunkEqual = true;
var ra = Rle((x, y) => a.FlagsAt(new TileCoord(x, y)), -100, -100, -37, -37);
var rb = Rle((x, y) => b.FlagsAt(new TileCoord(x, y)), -100, -100, -37, -37);
var bytesA = JsonSerializer.Serialize(ra, jsonOpts);
var bytesB = JsonSerializer.Serialize(rb, jsonOpts);
chunkEqual = bytesA == bytesB;
Console.WriteLine($"  signatures identical : {sigEqual} ({a.CanonicalSignature})");
Console.WriteLine($"  chunk bytes identical (64x64 sample) : {chunkEqual}");
Console.WriteLine("  (2066: generation is single-threaded and a pure function of the coordinate, so §8-6 parallelism N/A — no shared state to race.)");
Console.WriteLine();

// =================================================================================
// §8-1  wire cost — RLE run density at core / residential / nature sample chunks
//       lattice today  vs  irregular probe (diagonal boulevards)
// =================================================================================
Console.WriteLine("## §8-1 Wire cost — RLE runs & serialized bytes per 64x64 chunk (32000², spacing 24)");
Console.WriteLine("  sample        worldTile(cx,cy)   lattice runs  lat.jsonB   tiered runs  tier.jsonB   diagonal runs  diag.jsonB");
int half = 32000 / 2;
(int cx, int cy, string label)[] samples =
{
    (250, 250, "core        "),
    (290, 290, "residential "),
    (360, 360, "fringe      "),
    (499, 499, "nature(corner)")
};
int sp = 24;
// The recommended tiered network (§6.3), modelled at tile level: core + residential
// keep the lattice unchanged; the fringe coarsens (pitch 48); beyond the settled
// extent nature has NO lattice — only a few routed arterials. Zone bands are the
// same centre-distance bands the zone rule uses.
TileFlags Tiered(int x, int y)
{
    var nx = x / (double)half;
    var ny = y / (double)half;
    var d = Math.Sqrt(nx * nx + ny * ny);
    if (d < 0.55) // core + residential — the bulk: lattice retained deliberately
        return (Mod(x, sp) == 0 || Mod(y, sp) == 0) ? (TileFlags.Land | TileFlags.Road) : TileFlags.Land;
    if (d < 0.85) // industrial / fringe — coarser pitch
        return (Mod(x, 48) == 0 || Mod(y, 48) == 0) ? (TileFlags.Land | TileFlags.Road) : TileFlags.Land;
    // nature — no lattice; a sparse trunk road every 512 tiles only
    return (Mod(x, 512) == 0 || Mod(y, 512) == 0) ? (TileFlags.Land | TileFlags.Road) : TileFlags.Land;
}
foreach (var (cx, cy, label) in samples)
{
    var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(cx, cy, -(half), -(half), 32000 - 1 - half, 32000 - 1 - half);
    var latRuns = Rle((x, y) => (Mod(x, sp) == 0 || Mod(y, sp) == 0) ? (TileFlags.Land | TileFlags.Road) : TileFlags.Land, minX, minY, maxX, maxY);
    var tierRuns = Rle(Tiered, minX, minY, maxX, maxY);
    var diagRuns = Rle((x, y) => (Mod(x + y, sp) == 0 || Mod(x - y, sp) == 0) ? (TileFlags.Land | TileFlags.Road) : TileFlags.Land, minX, minY, maxX, maxY);
    var lb = JsonBytes(latRuns, jsonOpts);
    var tb = JsonBytes(tierRuns, jsonOpts);
    var db = JsonBytes(diagRuns, jsonOpts);
    Console.WriteLine($"  {label}   ({cx},{cy})   {latRuns.Count,10:N0}  {lb,9:N0}   {tierRuns.Count,10:N0}  {tb,9:N0}   {diagRuns.Count,10:N0}  {db,9:N0}");
}
Console.WriteLine("  tiered = §6.3 model (lattice in core+residential, pitch 48 in fringe, no lattice in nature).");
Console.WriteLine("  diagonal = worst-case irregular probe ((x±y)%24==0) — an upper bound on the cost of losing the grid.");
Console.WriteLine();

// =================================================================================
// §8-2  overview fidelity — % of chunks whose dominant terrain is < 55% (ambiguous)
// =================================================================================
Console.WriteLine("## §8-2 Overview dominance — % 64x64 chunks with no terrain >= 55% (a lattice base world)");
{
    long ambiguous = 0, total = 0;
    var rng = new Random(1234);
    for (var i = 0; i < 20000; i++)
    {
        var cx = rng.Next(0, 500);
        var cy = rng.Next(0, 500);
        var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(cx, cy, -half, -half, 32000 - 1 - half, 32000 - 1 - half);
        long road = 0, land = 0, water = 0;
        for (var y = minY; y <= maxY; y++)
        for (var x = minX; x <= maxX; x++)
        {
            var f = big.FlagsAt(new TileCoord(x, y));
            if ((f & TileFlags.Water) != 0) water++;
            else if ((f & TileFlags.Road) != 0) road++;
            else if ((f & TileFlags.Land) != 0) land++;
        }
        var area = (long)(maxX - minX + 1) * (maxY - minY + 1);
        var maxShare = Math.Max(land, Math.Max(road, water)) / (double)area;
        if (maxShare < 0.55) ambiguous++;
        total++;
    }
    Console.WriteLine($"  sampled {total:N0} chunks; ambiguous (dominant < 55%): {ambiguous} ({ambiguous * 100.0 / total:F2}%)");
    Console.WriteLine("  threshold from §8-2: < 2% ambiguous. (The lattice's ~9% road cover leaves a clear Land majority everywhere.)");
}
Console.WriteLine();

// =================================================================================
// §8-3  per-tile classification cost (unchanged by this card) + new zone cost
// =================================================================================
Console.WriteLine("## §8-3 Classification cost");
{
    var rng = new Random(7);
    var coords = new TileCoord[200000];
    for (var i = 0; i < coords.Length; i++) coords[i] = new TileCoord(rng.Next(-half, half), rng.Next(-half, half));
    // warm
    long sink = 0;
    for (var i = 0; i < coords.Length; i++) sink += (byte)big.FlagsAt(coords[i]);
    var swc = Stopwatch.StartNew();
    for (var i = 0; i < coords.Length; i++) sink += (byte)big.FlagsAt(coords[i]);
    swc.Stop();
    Console.WriteLine($"  Classify (FlagsAt): {swc.Elapsed.TotalMilliseconds * 1000.0 / coords.Length:F4} µs/tile over {coords.Length:N0} tiles (sink {sink})");
    // zone cost: time the assign loop by regenerating the 32000² map's lots
    var swz = Stopwatch.StartNew();
    var big2 = generator.Generate(new MapOptions());
    swz.Stop();
    Console.WriteLine($"  Generate incl. {big2.Lots.Count:N0} lot zones: {swz.ElapsedMilliseconds} ms total = {swz.Elapsed.TotalMilliseconds * 1000.0 / big2.Lots.Count:F4} µs/lot");
}
Console.WriteLine();

// =================================================================================
// Zone distribution — prove every class is representable and spatial
// =================================================================================
Console.WriteLine("## Zone distribution — 512², seed 1, defaults");
{
    var m = generator.Generate(new MapOptions { Seed = 1, Width = 512, Height = 512 });
    var counts = Enum.GetValues<MapZone>().ToDictionary(z => z, _ => 0);
    foreach (var lot in m.Lots) counts[lot.Zone]++;
    Console.WriteLine($"  lots={m.Lots.Count}");
    foreach (var kv in counts.OrderByDescending(k => k.Value))
        Console.WriteLine($"    {kv.Key,-12} {kv.Value,5}  ({kv.Value * 100.0 / m.Lots.Count,5:F1}%)");

    // coarse spatial read-out: zone at lots sampled along +x at y≈10
    Console.WriteLine("  zone along the +x axis (centre -> edge), 512² (lots containing (x,10)):");
    foreach (var x in new[] { 5, 60, 130, 200, 250 })
    {
        var lot = m.Lots.FirstOrDefault(l => l.Bounds.MinY <= 10 && l.Bounds.MaxY >= 10 && l.Bounds.MinX <= x && l.Bounds.MaxX >= x);
        Console.WriteLine($"    x≈{x,4}: {(lot is null ? "(no lot)" : lot.Zone.ToString())}");
    }
}
Console.WriteLine();
Console.WriteLine("DONE");
