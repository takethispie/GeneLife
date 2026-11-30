using Genelife.Map.Generation.Terrain;

namespace Genelife.Map.Generation.Settlement;

/// <summary>
/// Solves world-generation pass 6 — settlement siting
/// (<c>docs/research/world-generation/02-settlements-and-zoning/README.md</c> §3, §12 step A).
///
/// <para>
/// The shape is Azgaar's, which the study recommends stealing almost verbatim (§3.1): score
/// every candidate by geographical suitability, then walk the candidates best-first and
/// accept one as a settlement when it is far enough from everything already accepted. The
/// differences that matter here are the study's own — the coast is withdrawn (§10.1) so the
/// harbour term is gone and the river crossing carries its weight; placement is by
/// <b>rank, highest first</b>, so the Christaller ladder (§3.2) falls out instead of being
/// imposed afterwards.
/// </para>
///
/// <para>
/// Every decision is a pure function of the terrain model, the world seed and the tile
/// coordinate: the candidate walk is over an index array in a fixed order, and every
/// per-site draw is a positional hash, so two builds of the same world are identical.
/// </para>
/// </summary>
public static class SettlementSitingBuilder
{
    /// <summary>Per-mille habitability of a biome for the §3.1 biomeHabitability term.</summary>
    private static readonly int[] HabitatPerMille =
    {
        0, 0, 0, 0,              // None, Lake, River, Marsh
        150, 100,                // Alpine, Cliff
        300,                     // Tundra
        700,                     // BorealForest
        1000,                    // TemperateForest
        1000,                    // Grassland
        700,                     // DryGrass
        550,                     // Steppe
        450,                     // Shrubland
        200,                     // Desert
        600                      // Savanna
    };

    /// <summary>Per-mille fertility of a biome, one half of the §3.1 resourceAccess term.</summary>
    private static readonly int[] FertilityPerMille =
    {
        0, 0, 0, 0,
        100, 50,
        150, 500, 700, 1000, 600, 400, 250, 80, 500
    };

    public static SettlementSitingModel Build(TerrainModel terrain, ulong seed, SettlementOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(terrain);
        options ??= SettlementOptions.Default;

        var grid = terrain.Grid;
        var n = grid.CellCount;

        var waterDistance = ComputeWaterDistance(terrain);
        var blurredRelief = BoxBlur(terrain.ElevationDm, grid, radius: 4);

        var score = new int[n];
        var best = 0;
        for (var i = 0; i < n; i++)
        {
            score[i] = Score(terrain, options, seed, grid, waterDistance, blurredRelief, i);
            if (score[i] > best)
                best = score[i];
        }

        var settlements = Place(terrain, options, seed, grid, waterDistance, blurredRelief, score, best);
        return new SettlementSitingModel(terrain, options, settlements, score, waterDistance, best);
    }

    // ── §3.1 candidate scoring ───────────────────────────────────────────────

    private static int Score(
        TerrainModel terrain,
        SettlementOptions options,
        ulong seed,
        CoarseGrid grid,
        int[] waterDistance,
        int[] blurredRelief,
        int cell)
    {
        var terms = ComputeSiteTerms(terrain, options, seed, grid, waterDistance, blurredRelief, cell);

        var sum = (long)terms.Flatness * options.FlatnessWeightPerMille
                + (long)terms.Water * options.FreshWaterWeightPerMille
                + (long)terms.Crossing * options.CrossingWeightPerMille
                + (long)terms.Habitat * options.BiomeWeightPerMille
                + (long)terms.Resource * options.ResourceWeightPerMille
                + (long)terms.Defensible * options.DefensibilityWeightPerMille
                + (long)terms.Noise * options.NoiseWeightPerMille;

        return (int)(sum / 1000);
    }

    private readonly record struct SiteTerms(
        int Flatness, int Water, int Crossing, int Habitat, int Resource, int Defensible, int Noise);

    private static SiteTerms ComputeSiteTerms(
        TerrainModel terrain,
        SettlementOptions options,
        ulong seed,
        CoarseGrid grid,
        int[] waterDistance,
        int[] blurredRelief,
        int cell)
    {
        var cx = grid.CellXOf(cell);
        var cy = grid.CellYOf(cell);

        var slope = terrain.SlopePercent[cell];
        var flatness = Clamp(1000 - slope * 1000 / Math.Max(1, options.CriticalSlopePercent));

        var wd = waterDistance[cell];
        var water = 1000 * options.FreshWaterFalloffCells / (options.FreshWaterFalloffCells + wd);

        // River crossings are the strongest single attractor in a coastless world (§10.1):
        // a river cell scores by its size (flow accumulation) and by how buildable its bank is.
        var crossing = 0;
        if (terrain.Water[cell] == WaterClass.River)
        {
            var riverSize = Clamp(terrain.FlowAccumulation[cell] * 1000 / Math.Max(1, options.CrossingFlowReferenceCells));
            crossing = riverSize * flatness / 1000;
        }

        var biome = terrain.Biome[cell];
        var habitat = biome < HabitatPerMille.Length ? HabitatPerMille[biome] : 0;

        // resourceAccess: a resource body (bare rock / scree) or fertile soil (§3.1).
        var rock = terrain.Material[cell] is (byte)MaterialId.Rock or (byte)MaterialId.Scree ? 800 : 0;
        var fertile = biome < FertilityPerMille.Length ? FertilityPerMille[biome] : 0;
        var resource = Math.Max(rock, fertile);

        // defensibility: a site standing above its neighbourhood (hilltop / spur), §3.1.
        var above = terrain.ElevationDm[cell] - blurredRelief[cell];
        var defensible = Clamp(above * 2);

        var noise = (int)(WorldRandom.Positional01(seed, PassIds.SettlementSiting, 0, cx, cy) * 1000);

        return new SiteTerms(flatness, water, crossing, habitat, resource, defensible, noise);
    }

    // ── §3.2 placement ───────────────────────────────────────────────────────

    private static Settlement[] Place(
        TerrainModel terrain,
        SettlementOptions options,
        ulong seed,
        CoarseGrid grid,
        int[] waterDistance,
        int[] blurredRelief,
        int[] score,
        int best)
    {
        var n = grid.CellCount;
        var order = new int[n];
        for (var i = 0; i < n; i++)
            order[i] = i;

        // Best-first, ties broken by index so the walk is total and reproducible.
        Array.Sort(order, (a, b) => score[b] != score[a] ? score[b].CompareTo(score[a]) : a.CompareTo(b));

        var floor = (int)((long)best * options.MinimumScorePerMilleOfBest / 1000);
        var accepted = new List<Settlement>(160);
        var counts = new int[Ranks.All.Length];

        foreach (var rank in Ranks.Descending)
        {
            var target = Ranks.TargetCount(rank);
            if (target <= 0)
                continue;

            foreach (var cell in order)
            {
                if (score[cell] < floor)
                    break;

                if (counts[(int)rank] >= target)
                    break;

                var cx = grid.CellXOf(cell);
                var cy = grid.CellYOf(cell);
                var tileX = grid.CentreTileX(cx);
                var tileY = grid.CentreTileY(cy);

                var radius = PickRadius(rank, seed, cx, cy, score[cell], best);
                if (!CanAccept(accepted, options, tileX, tileY, radius, rank))
                    continue;

                accepted.Add(Describe(terrain, options, seed, grid, waterDistance, blurredRelief, cell, tileX, tileY, rank, radius));
                counts[(int)rank]++;
            }
        }

        return accepted.ToArray();
    }

    private static float PickRadius(Rank rank, ulong seed, int cx, int cy, int score, int best)
    {
        var lo = Ranks.MinRadius(rank);
        var hi = Ranks.MaxRadius(rank);
        var draw = (float)WorldRandom.Positional01(seed, PassIds.SettlementSiting, (ushort)(100 + (int)rank), cx, cy);
        var quality = best <= 0 ? 0.5f : Math.Clamp((float)score / best, 0f, 1f);

        // Half the band from the draw, half from the site's quality, so the best site of a
        // rank is its largest and the map does not read as uniform discs.
        var t = 0.5f * draw + 0.5f * quality;
        return lo + (hi - lo) * t;
    }

    private static bool CanAccept(
        List<Settlement> accepted,
        SettlementOptions options,
        int x, int y, float radius, Rank rank)
    {
        var beltPercent = options.HardSeparationPercent;

        foreach (var s in accepted)
        {
            var dx = (long)x - s.X;
            var dy = (long)y - s.Y;
            var dist2 = dx * dx + dy * dy;

            // §3.2: the candidate needs its own rank's minimum spacing from every already-accepted
            // settlement (all of which are equal or higher rank, since placement runs top-down) — plus
            // the hard separation belt, so built-up areas never touch (pitfall #3).
            var spacing = Ranks.MinSpacing(rank);
            var belt = (float)beltPercent / 100f * (radius + s.Radius);
            var need = Math.Max(spacing, belt);

            if (dist2 < (long)need * need)
                return false;
        }

        return true;
    }

    // ── §3.3 footprint descriptor ────────────────────────────────────────────

    private static Settlement Describe(
        TerrainModel terrain,
        SettlementOptions options,
        ulong seed,
        CoarseGrid grid,
        int[] waterDistance,
        int[] blurredRelief,
        int cell,
        int tileX, int tileY,
        Rank rank,
        float radius)
    {
        var terms = ComputeSiteTerms(terrain, options, seed, grid, waterDistance, blurredRelief, cell);
        var cx = grid.CellXOf(cell);
        var cy = grid.CellYOf(cell);

        var (downX, downY) = Downslope(terrain, grid, cell);
        var hasDirection = downX != 0 || downY != 0;

        var archetype = PickArchetype(terms, rank, hasDirection);
        var jitter = (float)WorldRandom.Positional01(seed, PassIds.SettlementSiting, 200, cx, cy);

        // Elongation from terrain for free (§3.3): a valley or river site is 2-3x longer along
        // the corridor than across it; a hilltop or crossroads site stays round.
        float aspect = archetype switch
        {
            SettlementArchetype.Riverside => 1.8f + 1.0f * jitter,
            SettlementArchetype.Mining => 1.4f + 0.8f * jitter,
            _ => 1.0f + 0.5f * jitter
        };

        var angle = hasDirection
            ? MathF.Atan2((float)downY, (float)downX)
            : (float)(jitter * Math.Tau);

        var nuclei = BuildNuclei(seed, cx, cy, rank, radius, angle, jitter);

        return new Settlement(tileX, tileY, rank, radius, aspect, angle, nuclei, archetype);
    }

    private static SettlementArchetype PickArchetype(SiteTerms t, Rank rank, bool hasDirection)
    {
        // Rank dominates the choice of archetype as it does the score: a Rank.City of the map is
        // the planned centre, everything else is named by its strongest term (§3.1).
        if (rank >= Rank.City)
            return SettlementArchetype.Planned;

        var best = Math.Max(Math.Max(t.Crossing, t.Resource), Math.Max(t.Defensible, t.Flatness));
        if (best == t.Resource && t.Resource > t.Crossing)
            return SettlementArchetype.Mining;
        if (best == t.Defensible && t.Defensible > t.Crossing)
            return SettlementArchetype.Hilltop;
        if (t.Crossing > 0 && hasDirection)
            return SettlementArchetype.Riverside;
        return SettlementArchetype.Crossroads;
    }

    private static Nucleus[] BuildNuclei(ulong seed, int cx, int cy, Rank rank, float radius, float angle, float jitter)
    {
        var count = rank switch
        {
            Rank.Metropolis or Rank.City => 3 + (int)(jitter * 3f),
            Rank.Town => 2 + (int)(jitter * 2f),
            Rank.Village => 1 + (int)(jitter * 2f),
            _ => 1
        };

        count = Math.Clamp(count, 1, 5);
        var nuclei = new Nucleus[count];
        nuclei[0] = new Nucleus(0, 0, 1f);

        for (var k = 1; k < count; k++)
        {
            var draw = (float)WorldRandom.Positional01(seed, PassIds.SettlementSiting, (ushort)(300 + k), cx, cy);
            var theta = angle + 2f * MathF.PI * k / count + (draw - 0.5f) * 0.8f;
            var dist = radius * (0.25f + 0.35f * draw);
            nuclei[k] = new Nucleus(
                (int)(MathF.Cos(theta) * dist),
                (int)(MathF.Sin(theta) * dist),
                0.5f + 0.5f * draw);
        }

        return nuclei;
    }

    private static (double X, double Y) Downslope(TerrainModel terrain, CoarseGrid grid, int cell)
    {
        var cx = grid.CellXOf(cell);
        var cy = grid.CellYOf(cell);
        if (cx <= grid.MinCellX || cx >= grid.MinCellX + grid.Columns - 1 ||
            cy <= grid.MinCellY || cy >= grid.MinCellY + grid.Rows - 1)
            return (0, 0);

        var east = terrain.ElevationDm[grid.Index(cx + 1, cy)];
        var west = terrain.ElevationDm[grid.Index(cx - 1, cy)];
        var north = terrain.ElevationDm[grid.Index(cx, cy + 1)];
        var south = terrain.ElevationDm[grid.Index(cx, cy - 1)];

        // Water flows downhill, so the corridor axis is the negated gradient.
        return (west - east, south - north);
    }

    // ── shared fields ────────────────────────────────────────────────────────

    /// <summary>Multi-source 8-connected BFS from every water cell, in coarse cells.</summary>
    private static int[] ComputeWaterDistance(TerrainModel terrain)
    {
        var grid = terrain.Grid;
        var cols = grid.Columns;
        var rows = grid.Rows;
        var n = grid.CellCount;

        var distance = new int[n];
        var queue = new int[n];
        var head = 0;
        var tail = 0;

        for (var i = 0; i < n; i++)
        {
            if (terrain.Water[i] != WaterClass.Dry)
            {
                distance[i] = 0;
                queue[tail++] = i;
            }
            else
            {
                distance[i] = int.MaxValue;
            }
        }

        while (head < tail)
        {
            var cell = queue[head++];
            var cx = cell % cols;
            var cy = cell / cols;
            var d = distance[cell];

            for (var oy = -1; oy <= 1; oy++)
            {
                for (var ox = -1; ox <= 1; ox++)
                {
                    if (ox == 0 && oy == 0)
                        continue;

                    var nx = cx + ox;
                    var ny = cy + oy;
                    if (nx < 0 || ny < 0 || nx >= cols || ny >= rows)
                        continue;

                    var ni = ny * cols + nx;
                    if (distance[ni] > d + 1)
                    {
                        distance[ni] = d + 1;
                        queue[tail++] = ni;
                    }
                }
            }
        }

        return distance;
    }

    private static int[] BoxBlur(short[] field, CoarseGrid grid, int radius)
    {
        var cols = grid.Columns;
        var rows = grid.Rows;
        var horizontal = new long[grid.CellCount];
        var result = new int[grid.CellCount];

        for (var y = 0; y < rows; y++)
        {
            long sum = 0;
            for (var x = 0; x < cols; x++)
            {
                sum += field[y * cols + x];
                if (x - radius - 1 >= 0)
                    sum -= field[y * cols + x - radius - 1];
                var lo = Math.Max(0, x - radius);
                horizontal[y * cols + x] = sum / (x - lo + 1);
            }
        }

        for (var x = 0; x < cols; x++)
        {
            long sum = 0;
            for (var y = 0; y < rows; y++)
            {
                sum += horizontal[y * cols + x];
                if (y - radius - 1 >= 0)
                    sum -= horizontal[(y - radius - 1) * cols + x];
                var lo = Math.Max(0, y - radius);
                result[y * cols + x] = (int)(sum / (y - lo + 1));
            }
        }

        return result;
    }

    private static int Clamp(int value) => Math.Clamp(value, 0, 1000);
}
