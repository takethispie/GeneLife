using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Genelife.Api.DTOs;
using Genelife.Map;

// Measurement harness for card t_1d79ec9c — the overview tier renders one flat
// colour because a cell is the DOMINANT terrain of a 64x64-tile chunk and roads
// (~3.5% of tiles) / water (~2%) can never dominate 4096 tiles.
//
// It measures the REAL generated 32000x32000 world (MapGenerator -> the network's own
// predicates) and reports, for the candidate overview encodings:
//   - the exact O(area) per-chunk scan cost (the naive way) vs the closed-form
//     O(chunks) count the generator can afford, and how often they disagree;
//   - the RLE run count, class mix and JSON payload size at cell sizes 64/32/16;
//   - PNG evidence of the overview vs the tile view for correspondence.
//
//   dotnet run -c Release --project tools/measure-t1d79ec9c            # report
//   dotnet run -c Release --project tools/measure-t1d79ec9c -- images <dir>

var jsonOpts = new JsonSerializerOptions(JsonSerializerDefaults.Web);
var generator = new MapGenerator();
const double SparseMax = 0.055;
const double SettledMax = 0.095;

static long Ws() { var p = Process.GetCurrentProcess(); p.Refresh(); return p.WorkingSet64; }
static string Mb(long b) => $"{b / 1024.0 / 1024.0:F1} MB";
long JsonBytes(object value) => Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(value, jsonOpts));

// The v2 overview class of one cell, from its road-infrastructure fraction (the road
// lattice plus the stored segments). This is the signal that survives downsampling:
// water rides the lattice, and it also speckles roadless nature at ~2%, so it is not a
// usable class of its own (measured).
static string Classify(long built, long area, double sparseMax, double settledMax)
{
    if (area <= 0) return "None";
    var f = built / (double)area;
    if (f <= 0.0) return "Wild";
    if (f <= sparseMax) return "Sparse";
    if (f <= settledMax) return "Settled";
    return "Dense";
}

static string RoadClass(long built, long area) => Classify(built, area, SparseMax, SettledMax);

var swGen = Stopwatch.StartNew();
var world = generator.Generate(new MapOptions());
swGen.Stop();
var bounds = world.Options.Bounds;
var net = world.RoadNetwork!;
const int Extent = 32000;

Console.WriteLine("=== t_1d79ec9c — overview tier measurement harness ===");
Console.WriteLine($"{Environment.MachineName}  {Environment.OSVersion}  .NET {Environment.Version}");
Console.WriteLine("config: 32000x32000, seed 1, MapOptions.Default, MapGenerationOptions.Default (RoadSpacing 24, WaterFraction 0.02)");
Console.WriteLine($"Generate(): {swGen.ElapsedMilliseconds} ms; working set {Mb(Ws())}");
Console.WriteLine();

// ---- exact per-cell road-infrastructure counts (one tight pass per cell size) ----
(int cols, long[] built, long[] area) Exact(int cell)
{
    var cols = (Extent + cell - 1) / cell;
    var built = new long[cols * cols];
    var area = new long[cols * cols];
    for (var y = bounds.MinY; y <= bounds.MaxY; y++)
    {
        var rowBase = ((y - bounds.MinY) / cell) * cols;
        for (var x = bounds.MinX; x <= bounds.MaxX; x++)
        {
            var idx = rowBase + (x - bounds.MinX) / cell;
            if (net.IsLatticeRoad(x, y) || net.IsSegmentRoad(x, y)) built[idx]++;
            area[idx]++;
        }
    }
    return (cols, built, area);
}

// ---- RLE + payload ----------------------------------------------------------
(List<MapOverviewRun> runs, long nonWild, long cells, Dictionary<string, long> mix) Rle(int cell, (int cols, long[] built, long[] area) t, double sparseMax, double settledMax)
{
    var (cols, built, area) = t;
    var runs = new List<MapOverviewRun>();
    var mix = new Dictionary<string, long>();
    long nonWild = 0;
    for (var cy = 0; cy < cols; cy++)
    {
        var runStart = 0;
        string? runClass = null;
        for (var cx = 0; cx < cols; cx++)
        {
            var idx = cy * cols + cx;
            var cls = Classify(built[idx], area[idx], sparseMax, settledMax);
            if (cls != "Wild") nonWild++;
            mix[cls] = mix.GetValueOrDefault(cls) + 1;
            if (runClass is null) { runClass = cls; continue; }
            if (cls == runClass) continue;
            runs.Add(new MapOverviewRun { Row = cy, Start = runStart, Length = cx - runStart, Class = runClass });
            runStart = cx; runClass = cls;
        }
        runs.Add(new MapOverviewRun { Row = cy, Start = runStart, Length = cols - runStart, Class = runClass ?? "Wild" });
    }
    return (runs, nonWild, cols * (long)cols, mix);
}

// ---- timing: exact scan vs closed-form (O(chunks)) --------------------------
Console.WriteLine("## build cost — exact per-chunk count vs the closed-form O(chunks) path");
{
    var cols = MapChunkProtocol.ChunksPerSide(Extent);
    var sw = Stopwatch.StartNew();
    var t = Exact(64);
    sw.Stop();
    Console.WriteLine($"   exact O(area) scan, one cell size (64): {sw.ElapsedMilliseconds} ms ({Extent * (long)Extent:N0} tile predicates)");

    sw.Restart();
    long mismatches = 0, checkedCells = 0, worstDelta = 0;
    for (var cy = 0; cy < cols; cy++)
    for (var cx = 0; cx < cols; cx++)
    {
        var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
        var chunk = new MapBounds(minX, minY, maxX, maxY);
        var approx = ChunkTerrain.BuiltTiles(world, chunk);
        var idx = cy * cols + cx;
        var a = RoadClass(approx, t.area[idx]);
        var e = RoadClass(t.built[idx], t.area[idx]);
        if (a != e) mismatches++;
        worstDelta = Math.Max(worstDelta, Math.Abs(approx - t.built[idx]));
        checkedCells++;
    }
    sw.Stop();
    Console.WriteLine($"   closed-form O(chunks) count, all {checkedCells:N0} chunks: {sw.ElapsedMilliseconds} ms; class mismatches vs exact: {mismatches} ({mismatches * 100.0 / checkedCells:F2}%); worst tile-count delta {worstDelta}");
}
Console.WriteLine();

// ---- BEFORE (dominant) ------------------------------------------------------
{
    var cols = MapChunkProtocol.ChunksPerSide(Extent);
    var runs = new List<MapOverviewRun>();
    long nonLand = 0;
    for (var cy = 0; cy < cols; cy++)
    {
        var runStart = 0;
        string? runTerrain = null;
        for (var cx = 0; cx < cols; cx++)
        {
            var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
            var terrain = ChunkTerrain.Dominant(world, new MapBounds(minX, minY, maxX, maxY));
            if (terrain != "Land") nonLand++;
            if (runTerrain is null) { runTerrain = terrain; continue; }
            if (terrain == runTerrain) continue;
            runs.Add(new MapOverviewRun { Row = cy, Start = runStart, Length = cx - runStart, Class = runTerrain });
            runStart = cx; runTerrain = terrain;
        }
        runs.Add(new MapOverviewRun { Row = cy, Start = runStart, Length = cols - runStart, Class = runTerrain ?? "Land" });
    }
    Console.WriteLine("## BEFORE — current dominant-terrain raster (cell = 64)");
    Console.WriteLine($"   cells {cols}x{cols} = {cols * (long)cols:N0}; runs {runs.Count:N0} ({runs.Count / (double)cols:F2}/row); non-Land cells {nonLand} ({nonLand * 100.0 / (cols * (long)cols):F3}%); JSON {JsonBytes(runs):N0} bytes");
    Console.WriteLine();
}

// ---- AFTER (road-infrastructure classes) at several cell sizes --------------
Console.WriteLine($"## AFTER — road-infrastructure class raster (thresholds Wild 0, Sparse <={SparseMax * 100:F1}%, Settled <={SettledMax * 100:F1}%, Dense >{SettledMax * 100:F1}%)");
var after = new Dictionary<int, (int cols, long[] built, long[] area)>();
foreach (var cell in new[] { 64, 32, 16 })
{
    var t = Exact(cell);
    after[cell] = t;
    var (runs, nonWild, cells, mix) = Rle(cell, t, SparseMax, SettledMax);
    var mixStr = string.Join(" ", mix.OrderBy(k => k.Key).Select(kv => $"{kv.Key}={kv.Value * 100.0 / cells:F1}%"));
    Console.WriteLine($"   cell={cell}: cells {t.cols}x{t.cols}={cells:N0}; runs {runs.Count:N0} ({runs.Count / (double)t.cols:F2}/row); non-Wild {nonWild * 100.0 / cells:F1}%; JSON {JsonBytes(runs):N0} bytes");
    Console.WriteLine($"      class mix: {mixStr}");
}
Console.WriteLine();

// ---- threshold sensitivity at cell 64 (payload vs structure) ----------------
Console.WriteLine("## threshold sensitivity at cell 64 — runs & JSON vs the class boundaries");
foreach (var (t1, t2) in new[] { (0.03, 0.06), (0.045, 0.075), (0.055, 0.095), (0.06, 0.10) })
{
    var t = after[64];
    var (runs, nonWild, cells, mix) = Rle(64, t, t1, t2);
    var mixStr = string.Join(" ", mix.OrderBy(k => k.Key).Select(kv => $"{kv.Key}={kv.Value * 100.0 / cells:F1}%"));
    Console.WriteLine($"   Sparse<={t1 * 100:F1}% Settled<={t2 * 100:F1}%: runs {runs.Count:N0} ({runs.Count / (double)t.cols:F2}/row); non-Wild {nonWild * 100.0 / cells:F1}%; JSON {JsonBytes(runs):N0} bytes; {mixStr}");
}
Console.WriteLine();

if (args.Contains("images"))
{
    var outDir = args.SkipWhile(a => a != "images").Skip(1).FirstOrDefault() ?? ".";
    Directory.CreateDirectory(outDir);
    var t64 = after[64];

    (byte R, byte G, byte B) Colour(string cls) => cls switch
    {
        "Wild" => ((byte)47, (byte)93, (byte)58),
        "Sparse" => ((byte)120, (byte)150, (byte)70),
        "Settled" => ((byte)180, (byte)160, (byte)80),
        "Dense" => ((byte)220, (byte)110, (byte)60),
        _ => ((byte)20, (byte)20, (byte)20)
    };

    // Overview: one pixel per 64-tile chunk, coloured by road-infrastructure class.
    var (cols, built, area) = t64;
    var rgb = new byte[cols * cols * 3];
    for (var i = 0; i < cols * cols; i++)
    {
        var (r, g, b) = Colour(RoadClass(built[i], area[i]));
        var o = i * 3; rgb[o] = r; rgb[o + 1] = g; rgb[o + 2] = b;
    }
    Png.Write(Path.Combine(outDir, "overview-classes-32000.png"), cols, cols, rgb);
    Console.WriteLine($"   wrote overview-classes-32000.png ({cols}x{cols})");

    // Tile view of the centre 2048x2048, one pixel per tile: the road lattice is 1 tile
    // wide, so it must be sampled 1:1 to be visible at all.
    const int rect = 2048;
    var trgb = new byte[rect * rect * 3];
    for (var py = 0; py < rect; py++)
    for (var px = 0; px < rect; px++)
    {
        var x = -1024 + px;
        var y = -1024 + py;
        var f = world.FlagsAt(new TileCoord(x, y));
        var (r, g, b) = (f & TileFlags.Water) != 0 ? ((byte)47, (byte)107, (byte)163)
            : (f & TileFlags.Road) != 0 ? ((byte)120, (byte)121, (byte)130)
            : ((byte)47, (byte)129, (byte)69);
        var o = (py * rect + px) * 3; trgb[o] = r; trgb[o + 1] = g; trgb[o + 2] = b;
    }
    Png.Write(Path.Combine(outDir, "tiles-centre-2048.png"), rect, rect, trgb);
    Console.WriteLine($"   wrote tiles-centre-2048.png ({rect}x{rect}, world rect [-1024,1024]^2, 1:1)");

    // The overview cells for the same rect: 32x32 chunks of 64 tiles each.
    const int cc = rect / 64;
    var crgb = new byte[cc * cc * 3];
    var startCx = (0 - bounds.MinX) / 64 - cc / 2;
    for (var cy = 0; cy < cc; cy++)
    for (var cx = 0; cx < cc; cx++)
    {
        var idx = (startCx + cy) * cols + (startCx + cx);
        var (r, g, b) = Colour(RoadClass(built[idx], area[idx]));
        var o = (cy * cc + cx) * 3; crgb[o] = r; crgb[o + 1] = g; crgb[o + 2] = b;
    }
    Png.Write(Path.Combine(outDir, "overview-centre-rect.png"), cc, cc, crgb);
    Console.WriteLine($"   wrote overview-centre-rect.png ({cc}x{cc}, same world rect)");
}

Console.WriteLine("DONE");

/// <summary>Minimal PNG writer (RGB8, no filter).</summary>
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
