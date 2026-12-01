using System.Text;
using Genelife.Components.Gen;
using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Zoning;

// Measurement harness for card t_bae8d128 — "project the pipeline's zoning onto MapLot.Zone (P6)".
//
// Every figure names its extent, seed and generator config. Modes:
//   probe  — the lot-zone histogram, the class-distribution entropy, the §14.1 radial entropy
//            (how concentric the map is) and the pipeline's own land-use histogram, per
//            (extent, seed).
//   place  — can offices / schools / shelters (and houses / stores) be placed? Each kind is
//            probed on a FRESH world so one kind cannot starve the next.
//
// Usage: dotnet run --project tools/measure-t_bae8d128 -c Release -- probe 512 16000 s:20261130
//        dotnet run --project tools/measure-t_bae8d128 -c Release -- place 128 256 512

var appArgs = Environment.GetCommandLineArgs().Skip(1).ToArray();

// `dotnet run -c Release --nologo` forwards --nologo into the app's args; keep only ints.
var mode = appArgs.FirstOrDefault(a => a is "probe" or "place") ?? "probe";
var extents = appArgs.Where(a => int.TryParse(a, out _)).Select(int.Parse).ToArray();
if (extents.Length == 0)
    extents = new[] { 64, 128, 256, 512, 1024, 4096 };

var seeds = appArgs.Where(a => a.StartsWith("s:")).Select(a => int.Parse(a[2..])).ToArray();
if (seeds.Length == 0)
    seeds = new[] { 1, 12, 21, 31, 41, 61 };

if (mode == "place")
{
    PlaceProbe(extents, seeds);
    return;
}

if (appArgs.Contains("stress"))
{
    StressProbe(extents, seeds);
    return;
}

if (appArgs.Contains("sig"))
{
    foreach (var extent in extents)
        Console.WriteLine(
            $"{extent}: {new MapGenerator().Generate(new MapOptions { Width = extent, Height = extent }, MapGenerationOptions.Default).CanonicalSignature}");
    return;
}

Console.WriteLine($"# P6 zoning probe — {DateTime.UtcNow:O}");
foreach (var extent in extents)
{
    foreach (var seed in seeds)
    {
        var options = new MapOptions { Seed = seed, Width = extent, Height = extent };
        var map = new MapGenerator().Generate(options);

        // The pipeline's own land use, rebuilt exactly the way the generator built it.
        var terrainOptions = MapGenerator.ResolveTerrainOptions(options);
        var context = PassContext.ForProductWorld(options, MapGenerationOptions.Default, terrainOptions);
        var landUse = context.LandUse!;

        var lotZones = Histogram(map.Lots.Select(l => l.Zone.ToString()));
        var pipelineAtCentres = new Dictionary<string, int>();
        var settledLotZones = new Dictionary<string, int>();
        var pipelineSettled = new Dictionary<string, int>();
        foreach (var lot in map.Lots)
        {
            var cx = (lot.Bounds.MinX + lot.Bounds.MaxX) / 2;
            var cy = (lot.Bounds.MinY + lot.Bounds.MaxY) / 2;
            var raw = landUse.ClassifyAt(cx, cy);
            var key = Project(raw).ToString();
            pipelineAtCentres[key] = pipelineAtCentres.GetValueOrDefault(key) + 1;

            if (Zones.IsUrban(raw))
            {
                pipelineSettled[key] = pipelineSettled.GetValueOrDefault(key) + 1;
                var lz = lot.Zone.ToString();
                settledLotZones[lz] = settledLotZones.GetValueOrDefault(lz) + 1;
            }
        }

        // The study's §14.1 radial measure: for 24 radii spanning the footprint, sample 128
        // angles, take H(r)/log|C| (|C| = 8, the MapZone vocabulary), then the mean over radii.
        var lookup = LotLookup.Build(map.Lots, MapGenerationOptions.Default.RoadSpacing);
        var worldCentre = (X: (options.Bounds.MinX + options.Bounds.MaxX) / 2, Y: (options.Bounds.MinY + options.Bounds.MaxY) / 2);
        var lotRadial = RadialEntropy(
            (x, y) => lookup.TryGet(x, y, out var zone) ? zone.ToString() : "-",
            worldCentre,
            extent / 2);
        var pipelineRadial = RadialEntropy(
            (x, y) => Project(landUse.ClassifyAt(x, y)).ToString(),
            worldCentre,
            extent / 2);

        Console.WriteLine();
        Console.WriteLine($"## extent={extent} seed={seed} lots={map.Lots.Count}");
        Console.WriteLine(
            $"  allLots  H8 : lotZone={H8(lotZones):F4}  pipeline8class={H8(pipelineAtCentres):F4}");
        Console.WriteLine(
            $"  settled  H8 : lotZone={H8(settledLotZones):F4}  pipeline8class={H8(pipelineSettled):F4}  " +
            $"(the pipeline's urban lots)");
        Console.WriteLine(
            $"  radial   H8 : lotZone={lotRadial:F4}  pipeline8class={pipelineRadial:F4}  (about the world centre)");
        Console.WriteLine($"  map.zone     : {Format(lotZones)}");
        Console.WriteLine($"  pipeline@lot : {Format(pipelineAtCentres)}");
    }
}

// The production projection lives in Genelife.Map.Generation.Lots.MapZoneProjection; it is
// inlined here so the SAME harness compiles against the pre-change revision (where it does not
// exist) and the numbers before and after are produced by identical code.
static MapZone Project(Zone zone) => zone switch
{
    Zone.Nature or Zone.Scrub or Zone.Pasture or Zone.Arable or Zone.Orchard or Zone.Forest
        => MapZone.Wilderness,
    Zone.Hamlet => MapZone.Mixed,
    Zone.ResidentialLow or Zone.ResidentialMid or Zone.ResidentialHigh => MapZone.Residential,
    Zone.Core => MapZone.Commercial,
    Zone.Civic => MapZone.Civic,
    Zone.Park => MapZone.Park,
    Zone.IndustryLight or Zone.IndustryHeavy or Zone.Port or Zone.Quarry => MapZone.Industrial,
    _ => MapZone.Wilderness
};

static Dictionary<string, int> Histogram(IEnumerable<string> values)
{
    var result = new Dictionary<string, int>();
    foreach (var value in values)
        result[value] = result.GetValueOrDefault(value) + 1;
    return result;
}

static double Entropy(Dictionary<string, int> histogram)
{
    var total = histogram.Values.Sum();
    if (total == 0)
        return 0;
    var h = 0.0;
    foreach (var count in histogram.Values)
    {
        if (count == 0)
            continue;
        var p = count / (double)total;
        h -= p * Math.Log(p);
    }
    return h;
}

// The study's normalisation: H / log|C|, where |C| is the class vocabulary (8 MapZone classes).
static double H8(Dictionary<string, int> histogram) =>
    Entropy(histogram) / Math.Log(8);

// The map's §14.1 concentricity measure, on an arbitrary class sampler: for each of 24 radii,
// the normalised Shannon entropy (H/log 8) of the class distribution found at 128 angles on
// that radius, then the mean over radii. One class on every radius (a ring map) reads 0.
static double RadialEntropy(Func<int, int, string> classAt, (int X, int Y) centre, int maxRadius)
{
    const int radii = 24;
    const int angles = 128;
    var sum = 0.0;
    var counted = 0;

    for (var r = 1; r <= radii; r++)
    {
        var radius = maxRadius * r / (double)radii;
        var histogram = new Dictionary<string, int>();
        for (var a = 0; a < angles; a++)
        {
            var theta = Math.Tau * a / angles;
            var x = centre.X + (int)Math.Round(Math.Cos(theta) * radius);
            var y = centre.Y + (int)Math.Round(Math.Sin(theta) * radius);
            var key = classAt(x, y);
            if (key == "-")
                continue;
            histogram[key] = histogram.GetValueOrDefault(key) + 1;
        }

        if (histogram.Values.Sum() < 4)
            continue;
        sum += H8(histogram);
        counted++;
    }

    return counted == 0 ? 0 : sum / counted;
}

static string Format(Dictionary<string, int> histogram) =>
    string.Join("  ", histogram.OrderByDescending(p => p.Value).ThenBy(p => p.Key)
        .Select(p => $"{p.Key}={p.Value}"));

static void PlaceProbe(int[] extents, int[] seeds)
{
    Console.WriteLine($"# P6 placeability probe — {DateTime.UtcNow:O}");

    var kinds = new (string Name, BuildingKind Kind, Footprint Footprint)[]
    {
        ("office", BuildingKind.Office, BuildingFootprints.ForOffice(12)),
        ("school", BuildingKind.School, BuildingFootprints.ForSchool(40)),
        ("shelter", BuildingKind.Civic, BuildingFootprints.ForProperty(6, isShelter: true)),
        ("house", BuildingKind.Residential, BuildingFootprints.ForProperty(2)),
        ("store", BuildingKind.Store, new Footprint(4, 4)),
        // The largest footprint a lot can hold (the Basic-tier block, clamped to MaxDimension):
        // it needs a WHOLE free lot, so it is the harshest placement test there is.
        ("big23", BuildingKind.Residential, new Footprint(23, 23))
    };

    foreach (var extent in extents)
    {
        foreach (var seed in seeds)
        {
            var options = new MapOptions { Seed = seed, Width = extent, Height = extent };
            var map = new MapGenerator().Generate(options);

            var report = new StringBuilder();
            foreach (var (name, kind, footprint) in kinds)
            {
                // A fresh world per kind: one kind must not starve the next.
                var worldMap = new WorldMap();
                worldMap.Load(map, 1);

                var placed = 0;
                var error = "";
                for (var i = 0; i < 8; i++)
                {
                    var result = worldMap.TryChooseAnchor(kind, footprint, "probe", out var anchor, out _, out var message);
                    if (result != PlacementError.None)
                    {
                        error = $"{result}: {message}";
                        break;
                    }

                    var id = new NetworkId((ulong)(900_000 + extent * 1000 + seed * 10 + kinds.ToList().FindIndex(k => k.Name == name) * 20 + i));
                    worldMap.Place(id, kind, footprint, anchor, worldMap.ChooseEntry(footprint, anchor));
                    placed++;
                }

                report.Append($"    {name,-8} placed={placed}/8");
                if (placed < 8)
                    report.Append($"  ({error})");
                report.AppendLine();
            }

            Console.WriteLine($"\n## extent={extent} seed={seed} lots={map.Lots.Count}");
            Console.Write(report);
        }
    }
}

// How many buildings of each kind the map actually accepts — the population-stress measurement.
// The default StartSimulation world is 256² seed 1 with 2500 genoses (~135 six-tile residential
// blocks), so the Residential/Mixed lot supply is what this measures.
static void StressProbe(int[] extents, int[] seeds)
{
    Console.WriteLine($"# P6 placement-stress probe — {DateTime.UtcNow:O}");
    var kinds = new (string Name, BuildingKind Kind, Footprint Footprint, int Max)[]
    {
        ("res6x6", BuildingKind.Residential, new Footprint(6, 6), 300),
        ("res23x23", BuildingKind.Residential, new Footprint(23, 23), 300),
        ("office", BuildingKind.Office, BuildingFootprints.ForOffice(12), 300)
    };

    foreach (var extent in extents)
    {
        foreach (var seed in seeds)
        {
            var options = new MapOptions { Seed = seed, Width = extent, Height = extent };
            var map = new MapGenerator().Generate(options);

            var report = new StringBuilder();
            foreach (var (name, kind, footprint, max) in kinds)
            {
                var worldMap = new WorldMap();
                worldMap.Load(map, 1);
                var placed = 0;
                for (var i = 0; i < max; i++)
                {
                    if (worldMap.TryChooseAnchor(kind, footprint, "stress", out var anchor, out _, out _) != PlacementError.None)
                        break;
                    var id = new NetworkId((ulong)(800_000 + i + extent * 1000 + seed * 10 + name.Length));
                    worldMap.Place(id, kind, footprint, anchor, worldMap.ChooseEntry(footprint, anchor));
                    placed++;
                }

                report.Append($"    {name,-9} placed={placed}/{max}\n");
            }

            Console.WriteLine($"\n## extent={extent} seed={seed} lots={map.Lots.Count}");
            Console.Write(report);
        }
    }
}

/// <summary>The lot lattice keyed by its road pitch cell, for O(1) point → lot lookup.</summary>
internal sealed class LotLookup
{
    private readonly Dictionary<(int X, int Y), MapLot> lots = new();
    private readonly int spacing;

    private LotLookup(int spacing) => this.spacing = spacing;

    public static LotLookup Build(IReadOnlyList<MapLot> lots, int spacing)
    {
        var lookup = new LotLookup(spacing);
        foreach (var lot in lots)
            lookup.lots[((lot.Bounds.MinX - 1) / spacing, (lot.Bounds.MinY - 1) / spacing)] = lot;
        return lookup;
    }

    public bool TryGet(int x, int y, out MapZone zone)
    {
        if (lots.TryGetValue((FloorDiv(x, spacing), FloorDiv(y, spacing)), out var lot))
        {
            zone = lot.Zone;
            return true;
        }

        zone = default;
        return false;
    }

    private static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
            q--;
        return q;
    }
}
