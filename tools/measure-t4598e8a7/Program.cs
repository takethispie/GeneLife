using System.Diagnostics;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using Genelife.Api.DTOs;
using Genelife.Map;

// Measurement harness for card t_4598e8a7 — the revision of
// docs/research/road-network-zoning.md §6 after the measured finding that 93 % of
// road tiles are the plain RoadSpacing(24) lattice.
//
//   dotnet run -c Release --project tools/measure-t4598e8a7            # report
//   dotnet run -c Release --project tools/measure-t4598e8a7 -- images <dir>
//
// Nothing here is implemented in the generator: every variant is evaluated from the
// generator's own public surface (FlagsAt for water, RegionAt for the region,
// Segments for the routed network) over one real 32000x32000 seed-1 world, so the
// only thing that differs between columns is the lattice rule.
internal static class Program
{
    private static readonly JsonSerializerOptions JsonOpts = new(JsonSerializerDefaults.Web);
    private static GeneratedMap world = null!;
    private static RoadNetwork net = null!;
    private static MapBounds bounds;
    private static int sp;
    private static int seed;
    private static double centreX;
    private static double centreY;
    private static double coreRx;
    private static double coreRy;

    private const int MajorPitch = 120;   // 5 x RoadSpacing
    private const int DistrictCell = 480; // 4 x MajorPitch: one neighbourhood

    private static int Main(string[] args)
    {
        if (args.Length > 0 && args[0] == "images")
        {
            Images(args.Length > 1 ? args[1] : ".");
            return 0;
        }

        var generator = new MapGenerator();
        var swGen = Stopwatch.StartNew();
        world = generator.Generate(new MapOptions());
        swGen.Stop();
        net = world.RoadNetwork!;
        bounds = world.Options.Bounds;
        sp = Math.Max(4, world.RoadSpacing);
        seed = world.Options.Seed;
        centreX = (bounds.MinX + bounds.MaxX) / 2.0;
        centreY = (bounds.MinY + bounds.MaxY) / 2.0;
        coreRx = MapGenerationOptions.Default.CoreRadius * bounds.Width / 2.0;
        coreRy = MapGenerationOptions.Default.CoreRadius * bounds.Height / 2.0;

        Console.WriteLine("=== t_4598e8a7 — relaxed-lattice measurement harness ===");
        Console.WriteLine($"{Environment.MachineName}  {Environment.OSVersion}  .NET {Environment.Version}");
        Console.WriteLine($"world: {bounds.Width}x{bounds.Height}, seed {seed}, MapGenerationOptions.Default");
        Console.WriteLine($"  RoadSpacing={sp} CoreRadius={MapGenerationOptions.Default.CoreRadius} " +
                          $"ResidentialRadius={MapGenerationOptions.Default.ResidentialRadius} " +
                          $"IndustrialRadius={MapGenerationOptions.Default.IndustrialRadius} " +
                          $"CollectorRings={MapGenerationOptions.Default.CollectorRings} " +
                          $"ArterialCount={MapGenerationOptions.Default.ArterialCount}");
        Console.WriteLine($"  generated in {swGen.ElapsedMilliseconds} ms; lots={world.Lots.Count:N0}; segments={net.Segments.Count:N0}");
        Console.WriteLine($"  SpecHash: {world.CanonicalSignature}");
        Console.WriteLine();

        Composition();
        Rings();

        var variants = new[] { Variant.Baseline, Variant.Prune, Variant.PruneWide, Variant.Districts, Variant.Warp, Variant.DistrictPitch };
        var windows = WindowMetrics(variants);
        WireCost(variants);
        Overview(variants);
        PerTileCost();
        LotIntegrity(variants, windows);
        Determinism();

        Console.WriteLine("DONE");
        return 0;
    }

    private static void Images(string outDir)
    {
        var generator = new MapGenerator();
        world = generator.Generate(new MapOptions { Seed = 1, Width = 32000, Height = 32000 });
        net = world.RoadNetwork!;
        bounds = world.Options.Bounds;
        sp = Math.Max(4, world.RoadSpacing);
        seed = world.Options.Seed;
        centreX = (bounds.MinX + bounds.MaxX) / 2.0;
        centreY = (bounds.MinY + bounds.MaxY) / 2.0;
        coreRx = MapGenerationOptions.Default.CoreRadius * bounds.Width / 2.0;
        coreRy = MapGenerationOptions.Default.CoreRadius * bounds.Height / 2.0;
        Directory.CreateDirectory(outDir);

        foreach (var v in new[] { Variant.Baseline, Variant.Prune, Variant.Districts, Variant.Warp, Variant.DistrictPitch })
            RenderWindow(v, -384, -384, 768, 768, 1, Path.Combine(outDir, $"relaxed-{v}-768.png"));

        foreach (var v in new[] { Variant.Baseline, Variant.Districts })
            RenderWindow(v, -2048, -2048, 4096, 4096, 4, Path.Combine(outDir, $"relaxed-{v}-4096.png"));

        // Where the ring collectors actually are: the inner ring sits at x = +2027 tiles.
        RenderWindow(Variant.Baseline, 1531, -512, 1024, 1024, 1, Path.Combine(outDir, "relaxed-ring-inner-1024.png"));
        RenderWindow(Variant.Baseline, -3072, -3072, 6144, 6144, 3, Path.Combine(outDir, "relaxed-core-rings-6144.png"));
    }

    // ---- 0. Today's composition -------------------------------------------------

    private static void Composition()
    {
        Console.WriteLine("## 0. Today's composition — the claim this card revises");
        long road = 0, onLattice = 0, seg = 0;
        var byRegion = new Dictionary<MapRegion, (long Road, long Area)>();
        var w = MakeWindow(Variant.Baseline, -384, -384, 768, 768, wide: false);
        for (var y = -384; y < 384; y++)
        for (var x = -384; x < 384; x++)
        {
            var r = net.RegionAt(x, y);
            var acc = byRegion.GetValueOrDefault(r);
            var isRoad = w.IsRoad(x, y);
            byRegion[r] = (acc.Road + (isRoad ? 1 : 0), acc.Area + 1);
            if (!isRoad) continue;
            road++;
            if (Mod(x, sp) == 0 || Mod(y, sp) == 0) onLattice++;
            if (w.SegAt(x, y) != 0) seg++;
        }
        Console.WriteLine($"  768x768 at the origin: road tiles {road:N0} ({road * 100.0 / (768 * 768):F1} % of window)");
        Console.WriteLine($"    on the plain {sp}-lattice: {onLattice:N0} = {onLattice * 100.0 / road:F1} % of road tiles");
        Console.WriteLine($"    drawn by a segment (arterial/ring/lane): {seg:N0} = {seg * 100.0 / road:F1} %");
        foreach (var kv in byRegion.OrderBy(k => k.Key))
            Console.WriteLine($"    region {kv.Key,-11} area {kv.Value.Area,7:N0}  road {kv.Value.Road,6:N0}  density {kv.Value.Road * 100.0 / kv.Value.Area:F1} %");

        Console.Write("  road density by probe (256-tile probe at +d on x):");
        foreach (var d in new[] { 0, 3000, 6000, 9000, 12000, 13500 })
        {
            var win = MakeWindow(Variant.Baseline, d - 128, -128, 256, 256, wide: false);
            long r0 = 0;
            for (var y = -128; y < 128; y++)
            for (var x = d - 128; x < d + 128; x++)
                if (win.IsRoad(x, y)) r0++;
            Console.Write($"  {d}:{r0 * 100.0 / (256 * 256):F1}%");
        }
        Console.WriteLine();

        var run = StraightRunStats(w);
        Console.WriteLine($"  straight street runs in the window: p50={run.P50} p95={run.P95} max={run.Max} tiles");
        var gaps = BlockGaps(w, 7);
        Console.WriteLine($"  block pitch along row y=7: p50={gaps.P50} min={gaps.Min} max={gaps.Max} distinct={gaps.Distinct}");
        Console.WriteLine($"  dead ends per 1,000 lattice road tiles: {DeadEndsPer1000(w):F2}");
        Console.WriteLine();
    }

    // ---- 1. Rings ----------------------------------------------------------------

    private static void Rings()
    {
        Console.WriteLine("## 1. Collector rings — CollectorRings=2, configured vs observable");
        var byClass = net.Segments.GroupBy(s => s.Class).ToDictionary(g => g.Key, g => g.Count());
        Console.WriteLine($"  segments by class: {string.Join(", ", byClass.Select(kv => $"{kv.Key}={kv.Value:N0}"))}");
        var coreRyLoc = MapGenerationOptions.Default.CoreRadius * bounds.Height / 2.0;
        Console.WriteLine($"  ring radii (code): rf = k/(rings+1) of the CORE radius; coreRx={coreRx:F0} coreRy={coreRyLoc:F0} tiles");

        for (var k = 1; k <= MapGenerationOptions.Default.CollectorRings; k++)
        {
            var rf = k / (double)(MapGenerationOptions.Default.CollectorRings + 1);
            int onRing = 0;
            const int samples = 720;
            var rx = rf * coreRx;
            var ry = rf * coreRy;
            for (var i = 0; i < samples; i++)
            {
                var th = 2.0 * Math.PI * i / samples;
                // The ring is a 1-tile line: a tile centre can sit up to 0.5 off it, so scan
                // radially for the nearest road tile instead of testing one exact point.
                for (var dr = -6; dr <= 6; dr++)
                {
                    var px = (int)Math.Round(centreX + (rx + dr) * Math.Cos(th));
                    var py = (int)Math.Round(centreY + (ry + dr) * Math.Sin(th));
                    if ((world.FlagsAt(new TileCoord(px, py)) & TileFlags.Road) == 0) continue;
                    onRing++;
                    break;
                }
            }
            Console.WriteLine($"    ring {k}: rf={rf:F3} radius x={rx:F0} y={ry:F0} tiles; road found on {onRing}/{samples} sampled points " +
                              $"({onRing * 100.0 / samples:F1} %)");
        }
        var inner = coreRx / (MapGenerationOptions.Default.CollectorRings + 1);
        Console.Write("  proposed ring ladder (fractions of the core radius):");
        foreach (var f in RingLadder)
            Console.Write($"  {f * coreRx:F0}");
        Console.WriteLine(" tiles");
        Console.WriteLine($"    rings inside the 768-tile origin window (r < 384): " +
                          string.Join(", ", RingLadder.Where(f => f * coreRx < 384).Select(f => $"{f * coreRx:F0}")) +
                          (RingLadder.All(f => f * coreRx >= 384) ? "none" : ""));
        Console.WriteLine($"  the 768-tile probe window reaches 384 tiles along x; the inner ring is at {inner:F0} tiles — {inner / 384:F1}x outside it.");
        Console.WriteLine("  wire format: MapTileRun carries TileFlags only (Land|Road|Water|Occupied|Reserved). RoadClass is NOT");
        Console.WriteLine("    serialised, so a 1-tile collector and a 1-tile local street are the same two bytes to both clients.");
        var sagitta = inner * (1 - Math.Cos(Math.PI / 32));
        Console.WriteLine($"  ring geometry: 32-point polyline -> chord {2 * inner * Math.Sin(Math.PI / 32):F0} tiles, sagitta {sagitta:F1} tiles");
        Console.WriteLine($"  ring circumference: {2 * Math.PI * inner:F0} tiles (core diameter {inner * 2:F0} tiles = {inner * 2.0 / bounds.Width * 100:F1} % of the world width)");
        Console.WriteLine();
    }

    // ---- 2. Window metrics -------------------------------------------------------

    private static Dictionary<Variant, Win> WindowMetrics(Variant[] variants)
    {
        Console.WriteLine("## 2. Variants over the same world — window metrics (768 at origin, 1:1)");
        Console.WriteLine("  variant        road%  on24%  deadEnds/1k  runP50  runP95 runMax  blockP50 blockP95 blockMax distinctPitch  fullRows");
        var windows = new Dictionary<Variant, Win>();
        foreach (var v in variants)
        {
            var w = MakeWindow(v, -384, -384, 768, 768, wide: v is Variant.PruneWide or Variant.Districts);
            windows[v] = w;
            long road = 0, on24 = 0;
            for (var y = -384; y < 384; y++)
            for (var x = -384; x < 384; x++)
                if (w.IsRoad(x, y))
                {
                    road++;
                    if (Mod(x, sp) == 0 || Mod(y, sp) == 0) on24++;
                }
            var rs = StraightRunStats(w);
            var gp = BlockGaps(w, 7);
            Console.WriteLine($"  {v,-14} {road * 100.0 / (768 * 768),5:F1} {on24 * 100.0 / Math.Max(1, road),5:F0}  " +
                              $"{DeadEndsPer1000(w),11:F2} {rs.P50,7} {rs.P95,6} {rs.Max,6} {gp.P50,8} {gp.P95,8} {gp.Max,7} {gp.Distinct,14} " +
                              $"{ContinuousLines(w),9}");
        }
        Console.WriteLine();
        return windows;
    }

    // ---- 3. Wire cost ------------------------------------------------------------

    private static void WireCost(Variant[] variants)
    {
        Console.WriteLine("## 3. Wire cost — MapTileRun count and JSON bytes per 64x64 chunk, by region (625 sampled chunks)");
        Console.WriteLine("  variant        region       chunks         runs    bytes   delta vs baseline");
        var columns = MapChunkProtocol.ChunksPerSide(bounds.Width);
        var samples = new List<(int Cx, int Cy)>();
        for (var cy = 4; cy < columns; cy += 20)
        for (var cx = 4; cx < columns; cx += 20)
            samples.Add((cx, cy));

        var perVariant = new Dictionary<Variant, Dictionary<MapRegion, (long Runs, long Bytes, int Chunks)>>();
        foreach (var v in variants)
        {
            var acc = new Dictionary<MapRegion, (long Runs, long Bytes, int Chunks)>();
            foreach (var (cx, cy) in samples)
            {
                var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
                var region = net.RegionAt((minX + maxX) / 2, (minY + maxY) / 2);
                var win = MakeWindow(v, minX, minY, maxX - minX + 1, maxY - minY + 1, wide: v is Variant.PruneWide or Variant.Districts);
                var runs = Rle(win, minX, minY, maxX, maxY);
                var a = acc.GetValueOrDefault(region);
                acc[region] = (a.Runs + runs.Count, a.Bytes + JsonBytes(runs), a.Chunks + 1);
            }
            perVariant[v] = acc;
        }

        var baseWire = perVariant[Variant.Baseline];
        foreach (var v in variants)
        foreach (var kv in perVariant[v].OrderBy(k => k.Key))
        {
            var b = baseWire.GetValueOrDefault(kv.Key);
            var delta = b.Bytes == 0 ? "      n/a" : $"{(kv.Value.Bytes - b.Bytes) * 100.0 / b.Bytes,7:F1} %";
            Console.WriteLine($"  {v,-14} {kv.Key,-11} {kv.Value.Chunks,6}  {kv.Value.Runs,12:N0} {kv.Value.Bytes,8:N0}  {delta}");
        }
        Console.WriteLine();
    }

    // ---- 4. Overview -------------------------------------------------------------

    private static void Overview(Variant[] variants)
    {
        Console.WriteLine("## 4. Overview fidelity — ambiguous dominant terrain (<55 %) over 4,000 sampled chunks");
        var columns = MapChunkProtocol.ChunksPerSide(bounds.Width);
        foreach (var v in variants)
        {
            var rng = new Random(1234);
            long ambiguous = 0, roadTiles = 0, all = 0;
            for (var i = 0; i < 4000; i++)
            {
                var cx = rng.Next(0, columns);
                var cy = rng.Next(0, columns);
                var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
                var win = MakeWindow(v, minX, minY, maxX - minX + 1, maxY - minY + 1, wide: v is Variant.PruneWide or Variant.Districts);
                long road = 0, land = 0, water = 0;
                for (var y = minY; y <= maxY; y++)
                for (var x = minX; x <= maxX; x++)
                {
                    var f = win.Flags(x, y);
                    if ((f & TileFlags.Water) != 0) water++;
                    else if ((f & TileFlags.Road) != 0) road++;
                    else land++;
                }
                var area = (long)(maxX - minX + 1) * (maxY - minY + 1);
                all += area;
                roadTiles += road;
                if (Math.Max(land, Math.Max(road, water)) / (double)area < 0.55) ambiguous++;
            }
            Console.WriteLine($"  {v,-14} ambiguous {ambiguous * 100.0 / 4000,5:F2} %   road share of sampled area {roadTiles * 100.0 / all,4:F1} %");
        }
        Console.WriteLine();
    }

    // ---- 5. Per-tile cost --------------------------------------------------------

    private static void PerTileCost()
    {
        Console.WriteLine("## 5. Per-tile cost of the lattice decision (200,000 random tiles, best of 3; segment lookup excluded — unchanged)");
        var rng = new Random(7);
        var coords = new TileCoord[200000];
        for (var i = 0; i < coords.Length; i++) coords[i] = new TileCoord(rng.Next(-16000, 16000), rng.Next(-16000, 16000));

        double Best(Func<int, int, bool> rule)
        {
            long s = 0;
            for (var p = 0; p < 2; p++)
            for (var i = 0; i < coords.Length; i++) s += rule(coords[i].X, coords[i].Y) ? 1 : 0;
            var best = double.MaxValue;
            for (var p = 0; p < 3; p++)
            {
                var t = Stopwatch.StartNew();
                for (var i = 0; i < coords.Length; i++) s += rule(coords[i].X, coords[i].Y) ? 1 : 0;
                t.Stop();
                best = Math.Min(best, t.Elapsed.TotalMilliseconds * 1000.0 / coords.Length);
            }
            GC.KeepAlive(s);
            return best;
        }

        Console.WriteLine($"  today (regionAt + Mod)                  {Best(LatticeBaseline):F4} µs/tile");
        Console.WriteLine($"  districts (region + 1-2 hash draws)     {Best(LatticeDistricts):F4} µs/tile");
        Console.WriteLine($"  warp (region + 8 hash draws)            {Best(LatticeWarp):F4} µs/tile");
        Console.WriteLine($"  per-district pitch/offset (3 hashes)    {Best(LatticeDistrictPitch):F4} µs/tile");
        Console.WriteLine();
    }

    // ---- 6. Lot integrity --------------------------------------------------------

    private static void LotIntegrity(Variant[] variants, Dictionary<Variant, Win> windows)
    {
        Console.WriteLine("## 6. Lot integrity — do the variant's streets stay off the lot interiors?");
        var inside = world.Lots
            .Where(l => l.Bounds.MinX >= -384 && l.Bounds.MaxX < 384 && l.Bounds.MinY >= -384 && l.Bounds.MaxY < 384)
            .ToList();
        var parcelTiles = inside.Sum(l => (long)l.Bounds.Width * l.Bounds.Height);
        Console.WriteLine($"  lots fully inside the 768 window: {inside.Count:N0}");
        foreach (var v in variants)
        {
            var w = windows[v];
            var intruded = 0;
            long lost = 0;
            foreach (var lot in inside)
            {
                var hit = 0;
                for (var y = lot.Bounds.MinY; y <= lot.Bounds.MaxY; y++)
                for (var x = lot.Bounds.MinX; x <= lot.Bounds.MaxX; x++)
                    if (w.IsRoad(x, y)) hit++;
                if (hit > 0) intruded++;
                lost += hit;
            }
            Console.WriteLine($"  {v,-14} lots with a street inside the parcel: {intruded,6:N0} = {intruded * 100.0 / Math.Max(1, inside.Count),5:F1} %   " +
                              $"parcel tiles lost: {lost * 100.0 / Math.Max(1, parcelTiles),5:F2} %");
        }
        Console.WriteLine();
    }

    // ---- 7. Determinism ----------------------------------------------------------

    private static void Determinism()
    {
        Console.WriteLine("## 7. Determinism — the variants are pure functions of (x, y, seed)");
        var a = MakeWindow(Variant.Districts, -200, -200, 400, 400, wide: true);
        var b = MakeWindow(Variant.Districts, -200, -200, 400, 400, wide: true);
        var same = true;
        for (var y = -200; y < 200 && same; y++)
        for (var x = -200; x < 200 && same; x++)
            same = a.Flags(x, y) == b.Flags(x, y);
        Console.WriteLine($"   districts: two independent evaluations of the same window identical: {same}");

        var s1 = new MapGenerator().Generate(new MapOptions { Seed = 1, Width = 4096, Height = 4096 });
        var s1b = new MapGenerator().Generate(new MapOptions { Seed = 1, Width = 4096, Height = 4096 });
        var s2 = new MapGenerator().Generate(new MapOptions { Seed = 2, Width = 4096, Height = 4096 });
        Console.WriteLine($"   segments reproduce across generator instances (4096², seed 1): " +
                          $"{s1.RoadNetwork!.Segments.SequenceEqual(s1b.RoadNetwork!.Segments)} ({s1.RoadNetwork.Segments.Count:N0} segments)");
        Console.WriteLine($"   a different seed moves the network: {!s1.RoadNetwork.Segments.SequenceEqual(s2.RoadNetwork!.Segments)}");
        Console.WriteLine();
    }

    // ============================ lattice rules ==================================

    private static bool LatticeBaseline(int x, int y) => net.IsLatticeRoad(x, y);

    private static bool LatticeDistricts(int x, int y)
    {
        var r = net.RegionAt(x, y);
        if (r == MapRegion.Nature) return false;
        // Major streets: every 120 tiles (5 blocks), two tiles wide, continuous.
        if (Mod(x, MajorPitch) is 0 or 1 || Mod(y, MajorPitch) is 0 or 1) return true;

        DistrictRule(x, y, r, out var pitch, out var q, out var dx, out var dy);
        var vLine = Mod(x, pitch) == 0 && Keep(0x51, FloorDiv(x, pitch), dy, q);
        var hLine = Mod(y, pitch) == 0 && Keep(0x52, FloorDiv(y, pitch), dx, q);
        return vLine || hLine;
    }

    /// <summary>One neighbourhood = one character: a pitch (24 = fine blocks, 48 = merged
    /// blocks) and a keep probability for its local lines. Districts of one region differ from
    /// each other, which is what stops the lattice being uniform edge to edge. The district index
    /// is read from a WARPED coordinate so a district's edge is a wavy line, not a 480-tile
    /// rectangle — without that the map reads as a checkerboard of square districts.</summary>
    private static void DistrictRule(int x, int y, MapRegion r, out int pitch, out double q, out int dx, out int dy)
    {
        var wx = x + (ValueNoise(x, y, 0x21, DistrictCell) - 0.5) * 180.0;
        var wy = y + (ValueNoise(x, y, 0x22, DistrictCell) - 0.5) * 180.0;
        dx = FloorDiv((int)Math.Round(wx), DistrictCell);
        dy = FloorDiv((int)Math.Round(wy), DistrictCell);
        var h = Noise01(dx, dy, seed ^ 0x5B);
        switch (r)
        {
            case MapRegion.Core when h < 0.35: pitch = sp; q = 0.95; break;
            case MapRegion.Core when h < 0.70: pitch = sp; q = 0.60; break;
            case MapRegion.Core: pitch = sp * 2; q = 0.90; break;
            case MapRegion.Residential when h < 0.28: pitch = sp; q = 0.92; break;
            case MapRegion.Residential when h < 0.62: pitch = sp; q = 0.55; break;
            case MapRegion.Residential: pitch = sp * 2; q = 0.85; break;
            case MapRegion.Industrial when h < 0.40: pitch = sp * 2; q = 0.55; break;
            case MapRegion.Industrial: pitch = sp * 4; q = 0.85; break;
            default: pitch = sp; q = 0.0; break;
        }
    }

    private static bool LatticeWarp(int x, int y)
    {
        var r = net.RegionAt(x, y);
        if (r == MapRegion.Nature) return false;
        if (r == MapRegion.Industrial) return Mod(x, sp * 2) == 0 || Mod(y, sp * 2) == 0;

        var dx = (ValueNoise(x, y, 0x11, 1024) - 0.5) * 12.0;
        var dy = (ValueNoise(x, y, 0x12, 1024) - 0.5) * 12.0;
        return DistToMultiple(x + dx, sp) <= 0.5 || DistToMultiple(y + dy, sp) <= 0.5;
    }

    private static bool LatticeDistrictPitch(int x, int y)
    {
        var r = net.RegionAt(x, y);
        if (r == MapRegion.Nature) return false;
        if (r == MapRegion.Industrial) return Mod(x, sp * 2) == 0 || Mod(y, sp * 2) == 0;

        const int cell = 192;
        var cx = FloorDiv(x, cell);
        var cy = FloorDiv(y, cell);
        var pick = Noise01(cx, cy, seed ^ 0x71);
        var pitch = pick < 0.34 ? 20 : pick < 0.67 ? 24 : 28;
        var ox = (int)(Noise01(cx, cy, seed ^ 0x72) * pitch);
        var oy = (int)(Noise01(cx, cy, seed ^ 0x73) * pitch);
        return Mod(x - ox, pitch) == 0 || Mod(y - oy, pitch) == 0;
    }

    private static double DistrictKeep(int x, int y, MapRegion r)
    {
        var dx = FloorDiv(x, DistrictCell);
        var dy = FloorDiv(y, DistrictCell);
        var h = Noise01(dx, dy, seed ^ 0x5B);
        return r switch
        {
            MapRegion.Core => h < 0.40 ? 0.98 : h < 0.85 ? 0.80 : 0.45,
            MapRegion.Residential => h < 0.30 ? 0.92 : h < 0.68 ? 0.55 : 0.18,
            _ => h < 0.45 ? 0.45 : h < 0.82 ? 0.22 : 0.0
        };
    }

    /// <summary>Rings a city actually needs, as fractions of the CORE radius: a geometric
    /// ladder so there is a distributor at every zoom, plus one at the city edge.</summary>
    private static readonly double[] RingLadder = { 1.0 / 20, 1.0 / 10, 0.2, 0.4, 0.6, 0.8 };

    private static Dictionary<long, byte>? ringTiles;

    /// <summary>The ladder's tiles, rasterised once (a 3-tile-wide band around each 32-gon
    /// ring) so the recommended variant can be measured with the rings it would generate.</summary>
    private static Dictionary<long, byte> RingTiles => ringTiles ??= BuildRingTiles();

    private static Dictionary<long, byte> BuildRingTiles()
    {
        var map = new Dictionary<long, byte>(400_000);
        const double tol = 1.5;         // 3 tiles wide, like an arterial
        const int samples = 32;
        foreach (var f in RingLadder)
        {
            var rx = f * coreRx;
            var ry = f * coreRy;
            for (var j = 0; j < samples; j++)
            {
                var a0 = 2.0 * Math.PI * j / samples;
                var a1 = 2.0 * Math.PI * (j + 1) / samples;
                double x1 = centreX + rx * Math.Cos(a0), y1 = centreY + ry * Math.Sin(a0);
                double x2 = centreX + rx * Math.Cos(a1), y2 = centreY + ry * Math.Sin(a1);
                var minX = (int)Math.Floor(Math.Min(x1, x2) - tol - 1);
                var maxX = (int)Math.Ceiling(Math.Max(x1, x2) + tol + 1);
                var minY = (int)Math.Floor(Math.Min(y1, y2) - tol - 1);
                var maxY = (int)Math.Ceiling(Math.Max(y1, y2) + tol + 1);
                for (var y = minY; y <= maxY; y++)
                for (var x = minX; x <= maxX; x++)
                {
                    var vx = x2 - x1;
                    var vy = y2 - y1;
                    var wx = x - x1;
                    var wy = y - y1;
                    var lenSq = vx * vx + vy * vy;
                    var t = lenSq <= double.Epsilon ? 0 : Math.Clamp((wx * vx + wy * vy) / lenSq, 0.0, 1.0);
                    var dx = x - (x1 + t * vx);
                    var dy = y - (y1 + t * vy);
                    if (dx * dx + dy * dy <= tol * tol)
                        map[((long)x << 32) ^ (uint)y] = 1;
                }
            }
        }
        return map;
    }

    private static bool Keep(int tag, int line, int cell, double q) =>
        q >= 0.999 || Noise01(line, cell, seed ^ tag) < q;

    private static double DistToMultiple(double v, int m) => Math.Abs(v - Math.Round(v / m) * m);

    private static double ValueNoise(double x, double y, int tag, int cell)
    {
        var fx = x / (double)cell;
        var fy = y / (double)cell;
        var ix = (int)Math.Floor(fx);
        var iy = (int)Math.Floor(fy);
        var tx = Smooth(fx - ix);
        var ty = Smooth(fy - iy);
        var v00 = Noise01(ix, iy, seed ^ tag);
        var v10 = Noise01(ix + 1, iy, seed ^ tag);
        var v01 = Noise01(ix, iy + 1, seed ^ tag);
        var v11 = Noise01(ix + 1, iy + 1, seed ^ tag);
        var a = v00 + (v10 - v00) * tx;
        var b = v01 + (v11 - v01) * tx;
        return a + (b - a) * ty;
    }

    private static double Smooth(double t) => t * t * (3.0 - 2.0 * t);

    private static double Noise01(int x, int y, int s)
    {
        var h = unchecked(
            (ulong)(uint)x * 0x9E3779B97F4A7C15UL ^
            (ulong)(uint)y * 0xC2B2AE3D27D4EB4FUL ^
            (ulong)(uint)s * 0x165667B19E3779F9UL);
        unchecked
        {
            h += 0x9E3779B97F4A7C15UL;
            h = (h ^ (h >> 30)) * 0xBF58476D1CE4E5B9UL;
            h = (h ^ (h >> 27)) * 0x94D049BB133111EBUL;
            h ^= h >> 31;
        }
        return (h >> 11) * (1.0 / 9007199254740992.0);
    }

    // ============================ windows ========================================

    private static Win MakeWindow(Variant v, int x0, int y0, int w, int h, bool wide)
    {
        var win = new Win(v, x0, y0, w, h);
        var tolWide = wide ? 1.5 : 0.5;
        foreach (var s in net.Segments)
        {
            var tol = s.Class is RoadClass.Arterial or RoadClass.Collector ? tolWide : 0.5;
            var minX = Math.Max(x0, (int)Math.Floor(Math.Min(s.X1, s.X2) - tol - 1));
            var maxX = Math.Min(x0 + w - 1, (int)Math.Ceiling(Math.Max(s.X1, s.X2) + tol + 1));
            var minY = Math.Max(y0, (int)Math.Floor(Math.Min(s.Y1, s.Y2) - tol - 1));
            var maxY = Math.Min(y0 + h - 1, (int)Math.Ceiling(Math.Max(s.Y1, s.Y2) + tol + 1));
            if (minX > maxX || minY > maxY) continue;
            for (var y = minY; y <= maxY; y++)
            for (var x = minX; x <= maxX; x++)
                if (PointSegmentDistanceSquared(x, y, s) <= tol * tol)
                    win.Seg[(y - y0) * w + (x - x0)] = 1;
        }
        return win;
    }

    private static double PointSegmentDistanceSquared(int px, int py, RoadSegment s)
    {
        double vx = s.X2 - s.X1, vy = s.Y2 - s.Y1;
        double wx = px - s.X1, wy = py - s.Y1;
        var lenSq = vx * vx + vy * vy;
        if (lenSq <= double.Epsilon) return wx * wx + wy * wy;
        var t = Math.Clamp((wx * vx + wy * vy) / lenSq, 0.0, 1.0);
        var dx = px - (s.X1 + t * vx);
        var dy = py - (s.Y1 + t * vy);
        return dx * dx + dy * dy;
    }

    // ============================ metrics ========================================

    private static (int P50, int P95, int Max) StraightRunStats(Win w)
    {
        var lens = new List<int>();
        for (var y = 0; y < w.H; y++)
        {
            var run = 0;
            for (var x = 0; x < w.W; x++)
            {
                if (w.IsRoad(w.X0 + x, w.Y0 + y)) run++;
                else { if (run > 1) lens.Add(run); run = 0; }
            }
            if (run > 1) lens.Add(run);
        }
        for (var x = 0; x < w.W; x++)
        {
            var run = 0;
            for (var y = 0; y < w.H; y++)
            {
                if (w.IsRoad(w.X0 + x, w.Y0 + y)) run++;
                else { if (run > 1) lens.Add(run); run = 0; }
            }
            if (run > 1) lens.Add(run);
        }
        if (lens.Count == 0) return (0, 0, 0);
        lens.Sort();
        return (lens[lens.Count / 2], lens[(int)(lens.Count * 0.95)], lens[^1]);
    }

    private static (int P50, int P95, int Min, int Max, int Distinct) BlockGaps(Win w, int row)
    {
        var gaps = new List<int>();
        var last = -1;
        for (var x = 0; x < w.W; x++)
        {
            if (!w.IsRoad(w.X0 + x, w.Y0 + row)) continue;
            if (last >= 0) gaps.Add(x - last);
            last = x;
        }
        if (gaps.Count == 0) return (0, 0, 0, 0, 0);
        gaps.Sort();
        return (gaps[gaps.Count / 2], gaps[(int)(gaps.Count * 0.95)], gaps[0], gaps[^1], gaps.Distinct().Count());
    }

    /// <summary>Rows and columns of the window that are a single unbroken street (>= 90 % road).
    /// This is the "one grid end to edge" read: today every 24th row is one.</summary>
    private static int ContinuousLines(Win w)
    {
        var count = 0;
        for (var y = 0; y < w.H; y++)
        {
            var road = 0;
            for (var x = 0; x < w.W; x++) if (w.IsRoad(w.X0 + x, w.Y0 + y)) road++;
            if (road >= w.W * 0.9) count++;
        }
        for (var x = 0; x < w.W; x++)
        {
            var road = 0;
            for (var y = 0; y < w.H; y++) if (w.IsRoad(w.X0 + x, w.Y0 + y)) road++;
            if (road >= w.H * 0.9) count++;
        }
        return count;
    }

    private static double DeadEndsPer1000(Win w)
    {
        long dead = 0, road = 0;
        for (var y = 1; y < w.H - 1; y++)
        for (var x = 1; x < w.W - 1; x++)
        {
            var px = w.X0 + x;
            var py = w.Y0 + y;
            if (!w.IsRoad(px, py) || w.SegAt(px, py) != 0) continue;
            road++;
            var n = (w.IsRoad(px - 1, py) ? 1 : 0) + (w.IsRoad(px + 1, py) ? 1 : 0) +
                    (w.IsRoad(px, py - 1) ? 1 : 0) + (w.IsRoad(px, py + 1) ? 1 : 0);
            if (n <= 1) dead++;
        }
        return road == 0 ? 0 : dead * 1000.0 / road;
    }

    // RLE exactly as SimulationEngine.BuildMapTileRuns (per row, chunk-local).
    private static List<MapTileRun> Rle(Win win, int minX, int minY, int maxX, int maxY)
    {
        var runs = new List<MapTileRun>(Math.Max(1, maxY - minY + 1));
        for (var y = minY; y <= maxY; y++)
        {
            var runStart = minX;
            var runFlags = win.Flags(runStart, y);
            for (var x = minX + 1; x <= maxX; x++)
            {
                var f = win.Flags(x, y);
                if (f == runFlags) continue;
                runs.Add(new MapTileRun { X = runStart - minX, Y = y - minY, Length = x - runStart, Flags = runFlags.ToString() });
                runStart = x;
                runFlags = f;
            }
            runs.Add(new MapTileRun { X = runStart - minX, Y = y - minY, Length = maxX - runStart + 1, Flags = runFlags.ToString() });
        }
        return runs;
    }

    private static long JsonBytes(List<MapTileRun> runs) =>
        Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(runs, JsonOpts));

    private static int Mod(int value, int modulus)
    {
        var result = value % modulus;
        return result < 0 ? result + modulus : result;
    }

    private static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0)) q--;
        return q;
    }

    // ============================ rendering ======================================

    private static void RenderWindow(Variant v, int x0, int y0, int w, int h, int step, string path)
    {
        var pw = w / step;
        var ph = h / step;
        var rgb = new byte[pw * ph * 3];
        var win = MakeWindow(v, x0, y0, w, h, wide: v is Variant.PruneWide or Variant.Districts);
        for (var py = 0; py < ph; py++)
        for (var px = 0; px < pw; px++)
        {
            var x = x0 + px * step;
            var y = y0 + py * step;
            var seg = win.SegAt(x, y) != 0 ||
                      (v == Variant.Districts && RingTiles.ContainsKey(((long)x << 32) ^ (uint)y));
            var road = win.IsRoad(x, y);
            byte r, g, b;
            if ((win.Flags(x, y) & TileFlags.Water) != 0) { r = 40; g = 90; b = 200; }
            else if (seg) { r = 225; g = 45; b = 45; }
            else if (road) { r = 24; g = 24; b = 28; }
            else
            {
                switch (net.RegionAt(x, y))
                {
                    case MapRegion.Core: r = 208; g = 116; b = 96; break;
                    case MapRegion.Residential: r = 118; g = 176; b = 112; break;
                    case MapRegion.Industrial: r = 206; g = 192; b = 104; break;
                    default: r = 78; g = 128; b = 92; break;
                }
            }
            var o = (py * pw + px) * 3;
            rgb[o] = r; rgb[o + 1] = g; rgb[o + 2] = b;
        }
        Png.Write(path, pw, ph, rgb);
        Console.WriteLine($"wrote {path} ({pw}x{ph}, rule={v})");
    }

    private enum Variant { Baseline, Prune, PruneWide, Districts, Warp, DistrictPitch }

    private sealed class Win
    {
        private readonly Variant variant;
        public readonly int X0, Y0, W, H;
        public readonly byte[] Seg;

        public Win(Variant variant, int x0, int y0, int w, int h)
        {
            this.variant = variant;
            X0 = x0; Y0 = y0; W = w; H = h;
            Seg = new byte[w * h];
        }

        public int SegAt(int x, int y)
        {
            var ix = x - X0;
            var iy = y - Y0;
            if (ix < 0 || iy < 0 || ix >= W || iy >= H) return 0;
            return Seg[iy * W + ix];
        }

        public bool IsRoad(int x, int y) => (Flags(x, y) & TileFlags.Road) != 0;

        public TileFlags Flags(int x, int y)
        {
            if (x < bounds.MinX || x > bounds.MaxX || y < bounds.MinY || y > bounds.MaxY) return TileFlags.None;
            if (SegAt(x, y) != 0) return TileFlags.Land | TileFlags.Road;
            if (variant == Variant.Districts && RingTiles.ContainsKey(((long)x << 32) ^ (uint)y))
                return TileFlags.Land | TileFlags.Road;
            if ((world.FlagsAt(new TileCoord(x, y)) & TileFlags.Water) != 0) return TileFlags.Water;
            var on = variant switch
            {
                Variant.Baseline => LatticeBaseline(x, y),
                Variant.Prune => LatticePrune(x, y, wide: false),
                Variant.PruneWide => LatticePrune(x, y, wide: true),
                Variant.Districts => LatticeDistricts(x, y),
                Variant.Warp => LatticeWarp(x, y),
                Variant.DistrictPitch => LatticeDistrictPitch(x, y),
                _ => false
            };
            return on ? TileFlags.Land | TileFlags.Road : TileFlags.Land;
        }

        // Uniform deterministic drop, no superblock character.
        private static bool LatticePrune(int x, int y, bool wide)
        {
            var r = net.RegionAt(x, y);
            if (r == MapRegion.Nature) return false;
            if (wide && (Mod(x, MajorPitch) is 0 or 1 || Mod(y, MajorPitch) is 0 or 1)) return true;
            var pitch = r == MapRegion.Industrial ? sp * 2 : sp;
            var q = r switch { MapRegion.Core => 0.90, MapRegion.Residential => 0.55, _ => 0.30 };
            var vLine = Mod(x, pitch) == 0 && Keep(0x51, FloorDiv(x, pitch), FloorDiv(y, 120), q);
            var hLine = Mod(y, pitch) == 0 && Keep(0x52, FloorDiv(y, pitch), FloorDiv(x, 120), q);
            return vLine || hLine;
        }
    }

    /// <summary>Minimal PNG writer (RGB8, no filter) so the harness emits viewable evidence without a dependency.</summary>
    private static class Png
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
}