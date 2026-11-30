using System.Security.Cryptography;
using System.Text;
using Genelife.Map;
using Genelife.Map.Generation.Terrain;

// ─────────────────────────────────────────────────────────────────────────────
// Supporting measurement tool for card t_b3a25ef7 — it does two things the card
// needs as evidence, and nothing else:
//
//   1. Does §8.2's per-contact adjacency invariant ("at every water-land contact
//      the water is darker than the land it touches") hold on the coarse model
//      the §11 test measures, and does the water half (L* < 45) hold? It does
//      NOT hold per contact — that is why §11's row was amended to the coarse
//      tier form, where the §8.4 ecotone does not exist.
//
//   2. A coarse-model digest per canonical seed, so the doc/test amendment can be
//      shown to have moved NO colour: the digests are identical before and after
//      the change. If one moves, a palette value changed by accident.
//
//   dotnet run -c Release --project tools/measure-t_b3a25ef7
//
// Not part of the solution's test tiers; it only measures.
// ─────────────────────────────────────────────────────────────────────────────

var extent = int.TryParse(Environment.GetEnvironmentVariable("MEASURE_EXTENT"), out var e) ? e : 16000;
var seeds = new int[] { 20261130, 1, 2, 7, 42, 3, 5, 11, 123, 999, 20260101, 7777 };

Console.WriteLine($"harness t_b3a25ef7 · extent={extent}x{extent} · {seeds.Length} seeds");

var worstOverall = double.NegativeInfinity;
var anyViolation = false;
var digestChain = new StringBuilder();

foreach (var seed in seeds)
{
    var model = TerrainModelBuilder.Build(new MapOptions { Seed = seed, Width = extent, Height = extent });
    var grid = model.Grid;
    var n = grid.CellCount;

    double lightestWater = double.NegativeInfinity;
    double worstWaterMinusLand = double.NegativeInfinity;   // > 0 means a contact violates the invariant
    string worstPair = "-";
    long contacts = 0;
    var histogram = new Dictionary<string, long>();
    var lightestLandByWater = new Dictionary<string, TerrainPalette.Role>();

    for (var i = 0; i < n; i++)
    {
        var w = model.Water[i];
        if (w == WaterClass.Dry)
            continue;

        var waterRole = TerrainPalette.RoleFor((BiomeId)model.Biome[i]);
        var waterL = waterRole.L;
        if (waterL > lightestWater) lightestWater = waterL;

        var cx = i % grid.Columns;
        var cy = i / grid.Columns;
        for (var d = 0; d < 4; d++)
        {
            var nx = cx + (d == 0 ? 1 : d == 2 ? -1 : 0);
            var ny = cy + (d == 1 ? 1 : d == 3 ? -1 : 0);
            if (nx < 0 || ny < 0 || nx >= grid.Columns || ny >= grid.Rows) continue;
            var j = ny * grid.Columns + nx;
            if (model.Water[j] != WaterClass.Dry) continue;   // only water→land contacts

            contacts++;
            var landRole = TerrainPalette.RoleFor((BiomeId)model.Biome[j]);
            var landL = landRole.L;
            var delta = waterL - landL;

            histogram[$"{waterRole.Name} → {landRole.Name}"] =
                histogram.GetValueOrDefault($"{waterRole.Name} → {landRole.Name}") + 1;
            if (!lightestLandByWater.TryGetValue(waterRole.Name, out var cur) || landL < cur.L)
                lightestLandByWater[waterRole.Name] = landRole;

            if (delta > worstWaterMinusLand)
            {
                worstWaterMinusLand = delta;
                worstPair = $"{waterRole.Name}(L{waterL:F1}) vs {landRole.Name}(L{landL:F1})";
            }
        }
    }

    var holds = worstWaterMinusLand < 0.0;
    anyViolation |= !holds;
    if (worstWaterMinusLand > worstOverall) worstOverall = worstWaterMinusLand;

    var digest = CoarseModelDigest(model);
    digestChain.Append(seed).Append(':').Append(digest).Append('\n');

    Console.WriteLine(
        $"seed {seed,-10} contacts {contacts,-9} lightestWaterL {lightestWater,5:F1} " +
        $"worst(waterL-landL) {worstWaterMinusLand,6:F1} [{(holds ? "OK" : "VIOLATION")}] " +
        $"modelDigest {digest[..16]}… worst {worstPair}");

    if (seed == 20261130)
    {
        Console.WriteLine("  --- water→land contact role histogram (seed 20261130) ---");
        foreach (var kv in histogram.OrderByDescending(k => k.Value))
            Console.WriteLine($"    {kv.Key,-40} {kv.Value}");
        Console.WriteLine("  --- per water-role: lightest land it touches ---");
        foreach (var kv in lightestLandByWater.OrderBy(k => k.Key))
            Console.WriteLine($"    {kv.Key,-16} lightest land touched = {kv.Value.Name} (L {kv.Value.L:F1})");
    }
}

Console.WriteLine($"WORST across all seeds: waterL-landL = {worstOverall:F1}  ({(anyViolation ? "invariant BROKEN somewhere" : "invariant HOLDS everywhere")})");
Console.WriteLine($"AGGREGATE model-digest chain sha256 = {Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(digestChain.ToString())))}");

// A deterministic digest of the coarse terrain model's fields — the "golden" the
// amendment must not move. Not the palette hex; the model bytes.
static string CoarseModelDigest(TerrainModel model)
{
    using var sha = SHA256.Create();
    var n = model.Grid.CellCount;
    var buffer = new byte[n * 4];
    for (var i = 0; i < n; i++)
    {
        var o = i * 4;
        buffer[o] = model.Biome[i];
        buffer[o + 1] = (byte)model.Water[i];
        buffer[o + 2] = (byte)(model.ElevationDm[i] & 0xFF);
        buffer[o + 3] = (byte)((model.ElevationDm[i] >> 8) & 0xFF);
    }

    return Convert.ToHexString(sha.ComputeHash(buffer));
}
