using Genelife.Map.Generation.Settlement;

namespace Genelife.Map.Generation.Zoning;

/// <summary>
/// Solves world-generation pass 7 — land use (§12 steps E–G, §8).
///
/// <para>
/// Stage E is the argmax of the independent per-class fields, evaluated at each block centroid of the
/// zoning lattice (§8.1; 32 tiles — two blocks per 64-tile chunk, so the shipped map varies below the
/// chunk it is sampled in). Stage F is the §8.4 polish: a few iterated-conditional-modes
/// passes with a signed compatibility matrix (Harris–Ullman's "compatibility and incompatibility of
/// land uses" in code) and a stochastic acceptance of worse moves, then a min-area merge. Stage G is
/// the lattice itself, which is what actually ships.
/// </para>
///
/// <para>
/// The lattice is the relaxation surface because with no roads yet (§8.1: the provisional lattice),
/// the block <i>is</i> the shippable zoning unit; §8.5's goal — districts that are
/// "rectangles-with-bites-out" rather than clean rectangles — is achieved by relaxing the blocks
/// directly. Every pass is a fixed-order scan with positional-hash acceptance, so the result is a pure
/// function of the world seed.
/// </para>
/// </summary>
public static class LandUseBuilder
{
    /// <summary>The number of classes in <see cref="Zone"/> — the width of the memoised score row.</summary>
    private const int ZoneCount = (int)Zone.Quarry + 1;

    public static LandUseModel Build(SettlementSitingModel siting, ulong seed, ZoneOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(siting);
        options ??= ZoneOptions.Default;

        var bounds = siting.Terrain.Grid.World;
        var bt = options.BlockTiles;

        var minBlockX = FloorDiv(bounds.MinX, bt);
        var minBlockY = FloorDiv(bounds.MinY, bt);
        var blocksX = FloorDiv(bounds.MaxX, bt) - minBlockX + 1;
        var blocksY = FloorDiv(bounds.MaxY, bt) - minBlockY + 1;

        var model = new LandUseModel(siting, options, seed, new Zone[blocksX * blocksY], blocksX, blocksY, minBlockX, minBlockY);

        // Stage E — the field argmax at each block centroid. The site context is the expensive part
        // of a class score and does not depend on the class, so it is built once per block and the
        // scores are memoised: the §8.4 relaxation below asks for the same class at the same block
        // many times, and a fine lattice (the study's 24-tile sub-lattice) multiplies that by 16.
        var contexts = new LandUseModel.SiteContext[model.Blocks.Length];
        var scores = new float[model.Blocks.Length * ZoneCount];
        Array.Fill(scores, float.NaN);

        for (var by = 0; by < blocksY; by++)
        {
            for (var bx = 0; bx < blocksX; bx++)
            {
                var x = model.BlockCentreTileX(minBlockX + bx);
                var y = model.BlockCentreTileY(minBlockY + by);
                var index = by * blocksX + bx;

                var ctx = model.ContextAt(x, y);
                contexts[index] = ctx;

                var candidates = model.Candidates(ctx);
                var best = candidates[0];
                var bestScore = double.NegativeInfinity;
                foreach (var c in candidates)
                {
                    var score = model.ClassScore(c, ctx);
                    scores[index * ZoneCount + (int)c] = (float)score;
                    if (score > bestScore)
                    {
                        bestScore = score;
                        best = c;
                    }
                }

                model.Blocks[index] = best;
            }
        }

        // Stage F — §8.4 relaxation, then min-area merge.
        Relax(model, options, contexts, scores);
        MergeUndersized(model, options);

        return model;
    }

    // ── §8.4 iterated conditional modes ──────────────────────────────────────

    private static void Relax(
        LandUseModel model,
        ZoneOptions options,
        LandUseModel.SiteContext[] contexts,
        float[] scores)
    {
        var bx = model.BlocksX;
        var by = model.BlocksY;
        var lambda = options.RelaxationIntensityWeightPerMille / 1000.0;
        var accept = options.RelaxationAcceptWorsePerMille / 1000.0;
        var candidates = new Zone[5];

        for (var pass = 0; pass < options.RelaxationPasses; pass++)
        {
            for (var y = 0; y < by; y++)
            {
                for (var x = 0; x < bx; x++)
                {
                    var index = y * bx + x;
                    var current = model.Blocks[index];

                    var n = 0;
                    candidates[n++] = current;
                    if (x > 0) AddUnique(candidates, ref n, model.Blocks[index - 1]);
                    if (x < bx - 1) AddUnique(candidates, ref n, model.Blocks[index + 1]);
                    if (y > 0) AddUnique(candidates, ref n, model.Blocks[index - bx]);
                    if (y < by - 1) AddUnique(candidates, ref n, model.Blocks[index + bx]);

                    var best = current;
                    var bestEnergy = Energy(model, current, x, y, bx, by, index, lambda, contexts, scores);

                    for (var c = 1; c < n; c++)
                    {
                        var e = Energy(model, candidates[c], x, y, bx, by, index, lambda, contexts, scores);
                        if (e < bestEnergy)
                        {
                            bestEnergy = e;
                            best = candidates[c];
                        }
                    }

                    if (best != current)
                    {
                        model.Blocks[index] = best;
                        continue;
                    }

                    // 10–20 % random acceptance of a worse move — the SLEUTH-like raggedness (§8.4).
                    if (n > 1 && WorldRandom.Positional01(model.Seed, PassIds.LandUse, (ushort)(0x0A00 + pass), index, y) < accept)
                    {
                        var pick = 1 + (int)(WorldRandom.Positional01(model.Seed, PassIds.LandUse, (ushort)(0x0B00 + pass), index, x) * (n - 1));
                        model.Blocks[index] = candidates[Math.Min(pick, n - 1)];
                    }
                }
            }
        }
    }

    private static double Energy(
        LandUseModel model,
        Zone c,
        int x,
        int y,
        int bx,
        int by,
        int index,
        double lambda,
        LandUseModel.SiteContext[] contexts,
        float[] scores)
    {
        var pair = 0;
        if (x > 0) pair += Compat(c, model.Blocks[index - 1]);
        if (x < bx - 1) pair += Compat(c, model.Blocks[index + 1]);
        if (y > 0) pair += Compat(c, model.Blocks[index - bx]);
        if (y < by - 1) pair += Compat(c, model.Blocks[index + bx]);

        var slot = index * ZoneCount + (int)c;
        var field = scores[slot];
        if (float.IsNaN(field))
        {
            field = (float)model.ClassScore(c, contexts[index]);
            scores[slot] = field;
        }

        return -pair + lambda * (1.0 - field);
    }

    private static void AddUnique(Zone[] buffer, ref int count, Zone zone)
    {
        for (var i = 0; i < count; i++)
        {
            if (buffer[i] == zone)
                return;
        }

        if (count < buffer.Length)
            buffer[count++] = zone;
    }

    /// <summary>
    /// §8.4 min-area merge: every connected component below the class minimum (§7) is absorbed into
    /// the adjacent class with the highest compatibility. At <see cref="ZoneOptions.BlockTiles"/> = 32
    /// a single block is 1 024 tiles — below most §7 minima — so the merge is a live step at this
    /// lattice (at the old 96-tile lattice it could only ever act on a single isolated block).
    /// </summary>
    private static void MergeUndersized(LandUseModel model, ZoneOptions options)
    {
        var area = options.BlockTiles * options.BlockTiles;

        for (var pass = 0; pass < options.MergePasses; pass++)
        {
            var changed = false;
            var visited = new bool[model.Blocks.Length];
            var stack = new Stack<int>();
            var component = new List<int>();

            for (var start = 0; start < model.Blocks.Length; start++)
            {
                if (visited[start])
                    continue;

                var zone = model.Blocks[start];
                var minBlocks = Math.Max(1, (ZoneMinimumTiles(zone) + area - 1) / area);

                component.Clear();
                stack.Push(start);
                visited[start] = true;
                while (stack.Count > 0)
                {
                    var index = stack.Pop();
                    component.Add(index);
                    var x = index % model.BlocksX;
                    var y = index / model.BlocksX;

                    TryVisit(model, visited, stack, x - 1, y, zone);
                    TryVisit(model, visited, stack, x + 1, y, zone);
                    TryVisit(model, visited, stack, x, y - 1, zone);
                    TryVisit(model, visited, stack, x, y + 1, zone);
                }

                if (component.Count >= minBlocks)
                    continue;

                var replacement = BestNeighbour(model, component, zone);
                if (replacement == zone)
                    continue;

                foreach (var index in component)
                    model.Blocks[index] = replacement;
                changed = true;
            }

            if (!changed)
                break;
        }
    }

    private static void TryVisit(LandUseModel model, bool[] visited, Stack<int> stack, int x, int y, Zone zone)
    {
        if (x < 0 || y < 0 || x >= model.BlocksX || y >= model.BlocksY)
            return;

        var index = y * model.BlocksX + x;
        if (!visited[index] && model.Blocks[index] == zone)
        {
            visited[index] = true;
            stack.Push(index);
        }
    }

    private static Zone BestNeighbour(LandUseModel model, List<int> component, Zone zone)
    {
        var best = zone;
        var bestCompat = int.MinValue;

        foreach (var index in component)
        {
            var x = index % model.BlocksX;
            var y = index / model.BlocksX;

            foreach (var (nx, ny) in new[] { (x - 1, y), (x + 1, y), (x, y - 1), (x, y + 1) })
            {
                if (nx < 0 || ny < 0 || nx >= model.BlocksX || ny >= model.BlocksY)
                    continue;

                var neighbour = model.Blocks[ny * model.BlocksX + nx];
                if (neighbour == zone)
                    continue;

                var compat = Compat(zone, neighbour);
                if (compat > bestCompat)
                {
                    bestCompat = compat;
                    best = neighbour;
                }
            }
        }

        return best;
    }

    /// <summary>§7's minimum district size, in tiles.</summary>
    private static int ZoneMinimumTiles(Zone zone) => zone switch
    {
        Zone.Core => 1500,
        Zone.ResidentialHigh => 2000,
        Zone.ResidentialMid => 2500,
        Zone.ResidentialLow => 1500,
        Zone.Civic => 400,
        Zone.IndustryLight => 1200,
        Zone.IndustryHeavy => 1500,
        Zone.Port => 600,
        Zone.Quarry => 400,
        Zone.Park => 300,
        Zone.Arable => 2000,
        Zone.Orchard => 800,
        Zone.Pasture => 2000,
        Zone.Forest => 4000,
        Zone.Scrub => 3000,
        _ => 0
    };

    /// <summary>
    /// The §8.4 compatibility matrix, a small signed table (Harris–Ullman's land-use compatibility in
    /// code). Positive pairs are attracted, negative pairs repelled; the magnitudes are the §8.4
    /// examples.
    /// </summary>
    private static int Compat(Zone a, Zone b)
    {
        if (a == b)
            return 0;

        if (a > b)
            (a, b) = (b, a);

        return (a, b) switch
        {
            (Zone.IndustryHeavy, Zone.ResidentialHigh) => -3,
            (Zone.IndustryHeavy, Zone.ResidentialMid) => -3,
            (Zone.IndustryHeavy, Zone.ResidentialLow) => -2,
            (Zone.IndustryLight, Zone.ResidentialHigh) => -2,
            (Zone.IndustryLight, Zone.ResidentialMid) => -1,
            (Zone.ResidentialLow, Zone.Port) => -1,
            (Zone.Core, Zone.IndustryHeavy) => -2,

            (Zone.IndustryHeavy, Zone.IndustryLight) => 2,
            (Zone.IndustryHeavy, Zone.Port) => 2,
            (Zone.IndustryHeavy, Zone.Quarry) => 2,
            (Zone.IndustryLight, Zone.Port) => 2,
            (Zone.Core, Zone.Civic) => 2,
            (Zone.Hamlet, Zone.ResidentialLow) => 2,

            (Zone.Core, Zone.ResidentialHigh) => 1,
            (Zone.Core, Zone.ResidentialMid) => 1,
            (Zone.Civic, Zone.ResidentialMid) => 1,
            (Zone.Park, Zone.ResidentialLow) => 1,
            (Zone.Park, Zone.ResidentialMid) => 1,
            (Zone.Park, Zone.ResidentialHigh) => 1,
            (Zone.Orchard, Zone.ResidentialLow) => 1,
            (Zone.Arable, Zone.Forest) => 1,
            (Zone.Arable, Zone.Pasture) => 1,
            (Zone.Arable, Zone.Orchard) => 1,
            (Zone.Forest, Zone.Pasture) => 1,
            (Zone.Forest, Zone.Scrub) => 1,
            (Zone.Pasture, Zone.Scrub) => 1,
            (Zone.Quarry, Zone.Scrub) => 1,
            _ => 0
        };
    }

    private static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
            q--;
        return q;
    }
}
