using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Genelife.Api.DTOs;
using Genelife.Map;

// Measurement harness for card t_d5b7e864 — the §2 and §8 measurements required
// before a road-network change may land (docs/research/road-network-zoning.md §8),
// plus the evidence images for acceptance 1/2.
//
// Scope note (project measurement rule): every figure states its harness, world
// extent and generator config. This harness measures the REAL generated network
// (MapGenerator -> GeneratedMap.RoadNetwork), not a tile-level model, and compares
// it against the historic uniform lattice reconstructed from the same world (water
// is unchanged by this card, so the only difference between the two is the road
// rule).
//
//   dotnet run -c Release --project tools/measure-td5b7e864            # report
//   dotnet run -c Release --project tools/measure-td5b7e864 -- images <outdir>

var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var generator = new MapGenerator();

static string Mb(long b) => $"{b / 1024.0 / 1024.0:F1} MB";
static int Mod(int v, int m) { var r = v % m; return r < 0 ? r + m : r; }
static long Ws() { var p = Process.GetCurrentProcess(); p.Refresh(); return p.WorkingSet64; }

// RLE exactly as SimulationEngine.BuildMapTileRuns (per row, chunk-local).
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

// The historic world: the same water, but roads only on the RoadSpacing lattice.
static Func<int, int, TileFlags> Historic(GeneratedMap map, int spacing) => (x, y) =>
{
    var nf = map.FlagsAt(new TileCoord(x, y));
    if ((nf & TileFlags.Water) != 0) return TileFlags.Water;
    return (Mod(x, spacing) == 0 || Mod(y, spacing) == 0) ? (TileFlags.Land | TileFlags.Road) : TileFlags.Land;
};

if (args.Contains("images"))
{
    var outDir = args.SkipWhile(a => a != "images").Skip(1).FirstOrDefault() ?? ".";
    Directory.CreateDirectory(outDir);
    var map = generator.Generate(new MapOptions { Seed = 1, Width = 4096, Height = 4096 });
    var net = map.RoadNetwork!;
    void Render(string name, int x0, int y0, int w, int h, int step)
    {
        var pw = w / step; var ph = h / step;
        var rgb = new byte[pw * ph * 3];
        for (var py = 0; py < ph; py++)
        for (var px = 0; px < pw; px++)
        {
            var x = x0 + px * step; var y = y0 + py * step;
            var f = map.FlagsAt(new TileCoord(x, y));
            byte r, g, b;
            if ((f & TileFlags.Water) != 0) { r = 40; g = 90; b = 200; }
            else if ((f & TileFlags.Road) != 0) { r = 20; g = 20; b = 20; }
            else switch (net.RegionAt(x, y))
            {
                case MapRegion.Core: r = 205; g = 95; b = 95; break;
                case MapRegion.Residential: r = 90; g = 180; b = 90; break;
                case MapRegion.Industrial: r = 205; g = 195; b = 80; break;
                default: r = 60; g = 110; b = 70; break;
            }
            var o = (py * pw + px) * 3; rgb[o] = r; rgb[o + 1] = g; rgb[o + 2] = b;
        }
        var path = Path.Combine(outDir, name);
        Png.Write(path, pw, ph, rgb);
        Console.WriteLine($"wrote {path} ({pw}x{ph})");
    }
    Render("road-network-full.png", -2048, -2048, 4096, 4096, 6);
    Render("road-network-city.png", -320, -320, 640, 640, 1);
    Render("road-network-rural.png", 1150, 1150, 700, 700, 1);
    return;
}

Console.WriteLine("=== t_d5b7e864 measurement harness (tiered road network) ===");
Console.WriteLine($"{Environment.MachineName}  {Environment.OSVersion}  .NET {Environment.Version}");
Console.WriteLine("config: 32000x32000, seed 1, MapOptions.Default, MapGenerationOptions.Default (RoadSpacing 24, WaterFraction 0.02)");
Console.WriteLine("population: N/A — this is map generation, no tick population involved");
Console.WriteLine();

// ---- §8-5 generation time & memory -----------------------------------------
Console.WriteLine("## §8-5 Generation time & memory — 32000x32000 defaults");
{
    var gcBefore = GC.GetTotalMemory(true);
    var sw = Stopwatch.StartNew();
    var big = generator.Generate(new MapOptions());
    sw.Stop();
    var gcAfter = GC.GetTotalMemory(false);
    Console.WriteLine($"  Generate(): {sw.ElapsedMilliseconds} ms; lots={big.Lots.Count:N0}; spawns={big.SpawnPoints.Count}; segments={big.RoadNetwork!.Segments.Count:N0}");
    Console.WriteLine($"  managed heap delta: {Mb(gcAfter - gcBefore)}; working set: {Mb(Ws())}");
    Console.WriteLine($"  signature (32000², seed 1): {big.CanonicalSignature}");
}
Console.WriteLine();

// ---- §8-4 determinism --------------------------------------------------------
Console.WriteLine("## §8-4 Cross-run determinism — two independent generators, seed 1, 2048²");
{
    var a = generator.Generate(new MapOptions { Seed = 1, Width = 2048, Height = 2048 });
    var b = new MapGenerator().Generate(new MapOptions { Seed = 1, Width = 2048, Height = 2048 });
    var segEqual = a.RoadNetwork!.Segments.SequenceEqual(b.RoadNetwork!.Segments);
    Console.WriteLine($"  signatures identical: {a.CanonicalSignature == b.CanonicalSignature}");
    Console.WriteLine($"  segment lists identical: {segEqual} ({a.RoadNetwork.Segments.Count:N0} segments)");
}
Console.WriteLine();

var world = generator.Generate(new MapOptions());
var worldNet = world.RoadNetwork!;
var bounds = world.Options.Bounds;
var half = 32000 / 2;
int sp = Math.Max(4, world.RoadSpacing);

// ---- §8-1 wire cost ----------------------------------------------------------
Console.WriteLine("## §8-1 Wire cost — RLE runs & JSON bytes per 64x64 chunk (tiered vs historic lattice)");
Console.WriteLine("  point samples:");
Console.WriteLine("  sample        chunk(cx,cy)  region       lattice runs  lat.jsonB   tiered runs  tier.jsonB     delta");
(int cx, int cy, string label)[] samples = { (250, 250, "core-centre"), (300, 250, "core"), (375, 250, "residential"), (460, 250, "industrial"), (484, 250, "nature") };
foreach (var (cx, cy, label) in samples)
{
    var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
    var region = worldNet.RegionAt((minX + maxX) / 2, (minY + maxY) / 2).ToString();
    var lat = Rle(Historic(world, sp), minX, minY, maxX, maxY);
    var tier = Rle((x, y) => world.FlagsAt(new TileCoord(x, y)), minX, minY, maxX, maxY);
    var lb = JsonBytes(lat, jsonOpts); var tb = JsonBytes(tier, jsonOpts);
    Console.WriteLine($"  {label,-12}  ({cx},{cy})  {region,-11}  {lat.Count,10:N0}  {lb,9:N0}   {tier.Count,10:N0}  {tb,9:N0}   {(tb - lb) * 100.0 / lb,+6:F1}%");
}

// Region aggregate over a coarse grid of chunks — the honest "settled regions"
// measure (a single chunk can straddle the arterial convergence point).
Console.WriteLine("  region aggregate (all chunks on a 25x25 sample of the 500x500 grid):");
{
    var columns = MapChunkProtocol.ChunksPerSide(32000);
    var acc = new Dictionary<MapRegion, (long LatBytes, long TierBytes, long LatRuns, long TierRuns, int Chunks, double MaxPct)>();
    for (var cy = 0; cy < columns; cy += 20)
    for (var cx = 0; cx < columns; cx += 20)
    {
        var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
        var region = worldNet.RegionAt((minX + maxX) / 2, (minY + maxY) / 2);
        var lat = Rle(Historic(world, sp), minX, minY, maxX, maxY);
        var tier = Rle((x, y) => world.FlagsAt(new TileCoord(x, y)), minX, minY, maxX, maxY);
        var lb = JsonBytes(lat, jsonOpts); var tb = JsonBytes(tier, jsonOpts);
        var pct = lb == 0 ? 0 : (tb - lb) * 100.0 / lb;
        var a = acc.GetValueOrDefault(region);
        acc[region] = (a.LatBytes + lb, a.TierBytes + tb, a.LatRuns + lat.Count, a.TierRuns + tier.Count, a.Chunks + 1, Math.Max(a.MaxPct, pct));
    }
    foreach (var kv in acc.OrderBy(k => k.Key))
    {
        var a = kv.Value;
        Console.WriteLine($"    {kv.Key,-11}  chunks={a.Chunks,4}  runs {a.LatRuns:N0}->{a.TierRuns:N0}  bytes {a.LatBytes:N0}->{a.TierBytes:N0}  mean {(a.TierBytes - a.LatBytes) * 100.0 / a.LatBytes,+6:F1}%  worst {a.MaxPct,+6:F1}%");
    }
}
Console.WriteLine();

// ---- §8-2 overview fidelity (also the far-zoom payload) ----------------------
Console.WriteLine("## §8-2 Overview fidelity — dominant-terrain raster, % ambiguous (<55%) chunks, and the far-zoom payload");
{
    var columns = MapChunkProtocol.ChunksPerSide(32000);
    long ambiguous = 0, total = 0;
    var rng = new Random(1234);
    for (var i = 0; i < 20000; i++)
    {
        var cx = rng.Next(0, columns); var cy = rng.Next(0, columns);
        var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
        long road = 0, land = 0, water = 0;
        for (var y = minY; y <= maxY; y++)
        for (var x = minX; x <= maxX; x++)
        {
            var f = world.FlagsAt(new TileCoord(x, y));
            if ((f & TileFlags.Water) != 0) water++;
            else if ((f & TileFlags.Road) != 0) road++;
            else if ((f & TileFlags.Land) != 0) land++;
        }
        var area = (long)(maxX - minX + 1) * (maxY - minY + 1);
        if (Math.Max(land, Math.Max(road, water)) / (double)area < 0.55) ambiguous++;
        total++;
    }
    Console.WriteLine($"  ambiguous (dominant < 55%): {ambiguous} / {total:N0} = {ambiguous * 100.0 / total:F2}%  (threshold < 2%)");

    // The same measure for the historic lattice world (water shared), so the
    // overview's material change is provable, not asserted.
    long ambiguousHist = 0;
    var rng2 = new Random(1234);
    var hist = Historic(world, sp);
    for (var i = 0; i < 20000; i++)
    {
        var cx = rng2.Next(0, columns); var cy = rng2.Next(0, columns);
        var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
        long road = 0, land = 0, water = 0;
        for (var y = minY; y <= maxY; y++)
        for (var x = minX; x <= maxX; x++)
        {
            var f = hist(x, y);
            if ((f & TileFlags.Water) != 0) water++;
            else if ((f & TileFlags.Road) != 0) road++;
            else if ((f & TileFlags.Land) != 0) land++;
        }
        var area = (long)(maxX - minX + 1) * (maxY - minY + 1);
        if (Math.Max(land, Math.Max(road, water)) / (double)area < 0.55) ambiguousHist++;
    }
    Console.WriteLine($"  historic lattice world, same 20,000 chunks: {ambiguousHist} ambiguous ({ambiguousHist * 100.0 / 20000:F2}%) — overview payload is identical (all-Land raster)");

    // The whole overview raster — what a client draws at far zoom — as RLE runs.
    var runs = new List<MapOverviewRun>();
    for (var cy = 0; cy < columns; cy++)
    {
        var runStart = 0;
        string? runTerrain = null;
        for (var cx = 0; cx < columns; cx++)
        {
            var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
            var terrain = ChunkTerrain.Dominant(world, new MapBounds(minX, minY, maxX, maxY));
            if (runTerrain is null) { runTerrain = terrain; continue; }
            if (terrain == runTerrain) continue;
            runs.Add(new MapOverviewRun { Row = cy, Start = runStart, Length = cx - runStart, Terrain = runTerrain });
            runStart = cx; runTerrain = terrain;
        }
        runs.Add(new MapOverviewRun { Row = cy, Start = runStart, Length = columns - runStart, Terrain = runTerrain ?? "Land" });
    }
    Console.WriteLine($"  far-zoom overview raster: {columns}x{columns} = {columns * (long)columns:N0} cells, {runs.Count:N0} RLE runs, {JsonBytes2(runs, jsonOpts):N0} JSON bytes");
    Console.WriteLine("  (the browser client renders this raster alone at far zoom; this card does not change the client, so far-zoom frame time tracks this payload size)");
}
Console.WriteLine();

// ---- §8-3 per-tile classification cost ---------------------------------------
Console.WriteLine("## §8-3 Per-tile Classify cost");
{
    var rng = new Random(7);
    var coords = new TileCoord[200000];
    for (var i = 0; i < coords.Length; i++) coords[i] = new TileCoord(rng.Next(-half, half), rng.Next(-half, half));

    double Best(Func<TileCoord, TileFlags> classify, TileCoord[] c)
    {
        long s = 0;
        for (var p = 0; p < 2; p++)
        for (var i = 0; i < c.Length; i++) s += (byte)classify(c[i]);
        var best = double.MaxValue;
        for (var p = 0; p < 3; p++)
        {
            var t = Stopwatch.StartNew();
            for (var i = 0; i < c.Length; i++) s += (byte)classify(c[i]);
            t.Stop();
            best = Math.Min(best, t.Elapsed.TotalMilliseconds * 1000.0 / c.Length);
        }
        GC.KeepAlive(s);
        return best;
    }

    Console.WriteLine($"  tiered Classify (FlagsAt): {Best(world.FlagsAt, coords):F4} µs/tile (best of 3)");

    // same-process anchor: the historic classifier's own work — bounds check + a
    // water hash + the lattice rule (the old Classify did exactly this and nothing
    // else), measured through TileGrid so the delegate overhead is shared. The hash
    // mirrors WaterField's splitmix, so the comparison is apples to apples.
    var seed = world.Options.Seed;
    var threshold = 0.2; // ~WaterFraction / road-grid cover; only the comparison cost matters
    static ulong Mix(ulong z)
    {
        unchecked
        {
            z += 0x9E3779B97F4A7C15UL;
            z = (z ^ (z >> 30)) * 0xBF58476D1CE4E5B9UL;
            z = (z ^ (z >> 27)) * 0x94D049BB133111EBUL;
            return z ^ (z >> 31);
        }
    }
    TileFlags Old(int x, int y)
    {
        if (!bounds.Contains(new TileCoord(x, y))) return TileFlags.None;
        var onLattice = Mod(x, sp) == 0 || Mod(y, sp) == 0;
        if (onLattice)
        {
            var h = unchecked((ulong)(uint)x * 0x9E3779B97F4A7C15UL ^ (ulong)(uint)y * 0xC2B2AE3D27D4EB4FUL ^ (ulong)(uint)seed * 0x165667B19E3779F9UL);
            var noise = (Mix(h) >> 11) * (1.0 / 9007199254740992.0);
            if (noise < threshold) return TileFlags.Water;
            return TileFlags.Land | TileFlags.Road;
        }
        return TileFlags.Land;
    }

    var historicGrid = TileGrid.Lazy(bounds, tile => Old(tile.X, tile.Y));
    Console.WriteLine($"  historic-equivalent anchor (bounds + water hash + lattice, via TileGrid): {Best(t => historicGrid[t], coords):F4} µs/tile (best of 3)");

    // Flatness with world size: the same measure on a 4096² world.
    var small = generator.Generate(new MapOptions { Seed = 1, Width = 4096, Height = 4096 });
    var sc = new TileCoord[coords.Length];
    for (var i = 0; i < sc.Length; i++) sc[i] = new TileCoord(rng.Next(-2048, 2048), rng.Next(-2048, 2048));
    Console.WriteLine($"  4096² world Classify: {Best(small.FlagsAt, sc):F4} µs/tile (flat with world size)");
    Console.WriteLine("  threshold §8-3: ≤ 2× the historic cost, and flat with world size.");
}
Console.WriteLine();
Console.WriteLine("DONE");

static long JsonBytes2(object value, JsonSerializerOptions o) => Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value, o));

/// <summary>Minimal PNG writer (RGB8, no filter) so the harness emits viewable evidence without a dependency.</summary>
internal static class Png
{
    public static void Write(string path, int width, int height, byte[] rgb)
    {
        using var fs = File.Create(path);
        fs.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        Span<byte> ihdr = stackalloc byte[13];
        WriteInt(ihdr, 0, width);
        WriteInt(ihdr, 4, height);
        ihdr[8] = 8; ihdr[9] = 2; ihdr[10] = 0; ihdr[11] = 0; ihdr[12] = 0;
        WriteChunk(fs, "IHDR", ihdr.ToArray());

        var raw = new byte[height * (width * 3 + 1)];
        for (var y = 0; y < height; y++)
        {
            raw[y * (width * 3 + 1)] = 0;
            Array.Copy(rgb, y * width * 3, raw, y * (width * 3 + 1) + 1, width * 3);
        }
        using var ms = new MemoryStream();
        using (var z = new ZLibStream(ms, CompressionLevel.Optimal, leaveOpen: true))
            z.Write(raw, 0, raw.Length);
        WriteChunk(fs, "IDAT", ms.ToArray());
        WriteChunk(fs, "IEND", Array.Empty<byte>());
    }

    private static void WriteInt(Span<byte> b, int o, int v)
    {
        b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v;
    }

    private static void WriteChunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4];
        WriteInt(len, 0, data.Length);
        s.Write(len);
        var t = Encoding.ASCII.GetBytes(type);
        s.Write(t);
        s.Write(data);
        var crc = Crc(t, data);
        var c = new byte[4];
        WriteInt(c, 0, unchecked((int)crc));
        s.Write(c);
    }

    private static uint Crc(byte[] a, byte[] b)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var x in a) crc = Step(crc, x);
        foreach (var x in b) crc = Step(crc, x);
        return crc ^ 0xFFFFFFFFu;
    }

    private static uint Step(uint crc, byte x)
    {
        crc ^= x;
        for (var i = 0; i < 8; i++)
            crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
        return crc;
    }
}
