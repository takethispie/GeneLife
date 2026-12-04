using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Terrain;
using SettlementRecord = Genelife.Map.Generation.Settlement.Settlement;

namespace Genelife.Map.Generation.Zoning;

/// <summary>
/// The land-use layer of a world — world-generation pass 7, the structural fix for the
/// concentric-ring complaint at the heart of
/// <c>docs/archive/world-generation/02-settlements-and-zoning/README.md</c>.
///
/// <para>
/// A tile's class is <b>the argmax of independent per-class score fields</b> (§2):
/// <c>zone = argmax_c S_c(x,y)</c>, where each <c>S_c</c> is built from that class's own nuclei,
/// its own terrain response and <b>its own noise salt</b>. Nothing here thresholds one shared
/// scalar; the shared urban-extent field <see cref="IntensityAt"/> is only a mild prior that
/// selects <i>which class set</i> competes (§0: "same argmax, class set swapped"), never which
/// class wins inside it. Because the fields' level sets cross rather than nest, districts come out
/// as wedges, pockets and peninsulas, and a class can appear twice in one city (Harris–Ullman).
/// </para>
///
/// <para>
/// The solution is at block resolution (§8.1): the fields are continuous, but the map that ships
/// is computed on the zoning lattice — 32 tiles, two blocks per 64-tile chunk, so the shipped map
/// can vary <i>inside</i> the chunk the client streams it in — then relaxed (§8.4). The chunk tier
/// samples this model per tile, so the shipped map cannot depend on chunk size or chunk order.
/// A tile's class is that lattice's class looked up at a <see cref="ZoneWarp"/>ed coordinate, so a
/// district edge meanders by a few tiles instead of stepping along the block grid; the lattice
/// itself stays the authority the manifest and the spec hash describe. The 69 % of the map the argmax
/// leaves as <see cref="Zone.Nature"/> takes its colour from the terrain's per-tile natural cover
/// (<c>TerrainModel.NaturalCoverAt</c>), not from the coarse region biome.
/// </para>
/// </summary>
public sealed class LandUseModel
{
    internal LandUseModel(
        SettlementSitingModel siting,
        ZoneOptions options,
        ulong seed,
        Zone[] blocks,
        int blocksX,
        int blocksY,
        int minBlockX,
        int minBlockY)
    {
        Siting = siting;
        Options = options;
        Seed = seed;
        Blocks = blocks;
        BlocksX = blocksX;
        BlocksY = blocksY;
        MinBlockX = minBlockX;
        MinBlockY = minBlockY;

        // The tile-scale edge warp is derived from the seed and the world bounds alone, so it is as
        // deterministic as the block map it deforms and adds no state a caller can observe.
        Warp = new ZoneWarp(seed, Terrain.Grid.World, options);
    }

    public SettlementSitingModel Siting { get; }
    public ZoneOptions Options { get; }
    public ulong Seed { get; }

    /// <summary>The shipped zone map, one class per block, row-major (block 0 at <see cref="MinBlockX"/>, <see cref="MinBlockY"/>).</summary>
    public Zone[] Blocks { get; }

    public int BlocksX { get; }
    public int BlocksY { get; }
    public int MinBlockX { get; }
    public int MinBlockY { get; }

    private TerrainModel Terrain => Siting.Terrain;

    // ── block geometry (§8.1) ────────────────────────────────────────────────

    public int BlockIndexOf(int tileX, int tileY)
    {
        var bx = FloorDiv(tileX, Options.BlockTiles) - MinBlockX;
        var by = FloorDiv(tileY, Options.BlockTiles) - MinBlockY;
        return by * BlocksX + bx;
    }

    public int BlockCentreTileX(int blockX) =>
        Math.Clamp(blockX * Options.BlockTiles + Options.BlockTiles / 2, Terrain.Grid.World.MinX, Terrain.Grid.World.MaxX);

    public int BlockCentreTileY(int blockY) =>
        Math.Clamp(blockY * Options.BlockTiles + Options.BlockTiles / 2, Terrain.Grid.World.MinY, Terrain.Grid.World.MaxY);

    public int BlockXOf(int index) => MinBlockX + index % BlocksX;

    public int BlockYOf(int index) => MinBlockY + index / BlocksX;

    /// <summary>
    /// The shipped class at a tile: the <b>block's</b> class, looked up at a domain-warped coordinate
    /// (<see cref="ZoneWarp"/>).
    ///
    /// <para>
    /// The block lattice is still the authority — it is what the argmax and the §8.4 relaxation compute,
    /// what the manifest and the spec hash describe, and what <see cref="Blocks"/> carries. What changes
    /// here is only the <i>sampling</i>: a smooth, deterministic, seed-derived displacement of up to a
    /// few tiles is applied to the query, so a district boundary follows the warp's level sets and
    /// meanders instead of stepping along the 32-tile block grid. Every consumer (the raster's
    /// <c>LandUse</c> byte, the road probes, the lot projection) reads this one method, so no data model
    /// and no wire format moves.
    /// </para>
    /// </summary>
    public Zone ClassifyAt(int tileX, int tileY)
    {
        var (dx, dy) = Warp.OffsetAt(tileX, tileY);
        var world = Terrain.Grid.World;
        var wx = Math.Clamp(tileX + dx, world.MinX, world.MaxX);
        var wy = Math.Clamp(tileY + dy, world.MinY, world.MaxY);
        return Blocks[BlockIndexOf(wx, wy)];
    }

    /// <summary>
    /// The block's own class at a tile, with no warp — the lattice before the tile-scale edge warp.
    /// This is the previous shipped rule, kept so validation, diagnostics and tests can tell the
    /// authority (<see cref="Blocks"/>) apart from the deformed sampling of it.
    /// </summary>
    public Zone ClassifyBlockAt(int tileX, int tileY) => Blocks[BlockIndexOf(tileX, tileY)];

    /// <summary>The seed-derived displacement field the tile classifier samples through.</summary>
    public ZoneWarp Warp { get; }

    /// <summary>
    /// The raw argmax at a tile, <b>before</b> block quantisation and relaxation. This is the
    /// continuous field the study describes; the shipped map is this quantised. Exposed so the
    /// §14 validation and the measurement harness can show the pre-relaxation field.
    /// </summary>
    public Zone ClassifyPoint(int tileX, int tileY) => Argmax(BuildContext(tileX, tileY));

    // ── §4 the urban-extent field ────────────────────────────────────────────

    /// <summary>The global, additive intensity field <c>I(x,y) = Σ_s I_s(x,y)</c> (§4).</summary>
    public double IntensityAt(int tileX, int tileY) => AccumulateIntensity(tileX, tileY, out _);

    /// <summary>
    /// The §4 "is this urban at all" mask at a tile, on the continuous field (pre block quantisation).
    /// Exposed because the §14.4 boundary test needs the mask below block resolution, which the shipped
    /// block map cannot carry by construction.
    /// </summary>
    public bool IsUrbanAt(int tileX, int tileY) => BuildContext(tileX, tileY).Urban;

    // ── §2 the per-class score fields ────────────────────────────────────────

    /// <summary>
    /// The candidate class set the argmax chooses from at a tile (§0 swaps the set with the urban mask;
    /// §7 narrows the urban set by the dominant settlement's rank). Exposed for the ring-test assertions,
    /// which must check the winner against the set it actually competed in.
    /// </summary>
    public Zone[] CandidatesAt(int tileX, int tileY)
    {
        var ctx = BuildContext(tileX, tileY);
        return ctx.Urban ? AllowedUrban(ctx.Dominant) : Zones.Rural;
    }

    /// <summary>The score of one class's own field at a tile — the quantity the argmax consumes.</summary>
    public double ClassScoreAt(Zone zone, int tileX, int tileY) => ClassScore(zone, BuildContext(tileX, tileY));

    /// <summary>
    /// The site context at a tile, for a caller that evaluates several classes at one coordinate
    /// (<see cref="LandUseBuilder"/> caches it per lattice block: it is the expensive part, and it
    /// does not depend on the class).
    /// </summary>
    internal SiteContext ContextAt(int tileX, int tileY) => BuildContext(tileX, tileY);

    /// <summary>The candidate set a context competes in — the block's argmax domain.</summary>
    internal Zone[] Candidates(in SiteContext ctx) => ctx.Urban ? AllowedUrban(ctx.Dominant) : Zones.Rural;


    private Zone Argmax(SiteContext ctx)
    {
        var candidates = ctx.Urban ? AllowedUrban(ctx.Dominant) : Zones.Rural;
        var best = candidates[0];
        var bestScore = ClassScore(best, ctx);

        for (var i = 1; i < candidates.Length; i++)
        {
            var c = candidates[i];
            var score = ClassScore(c, ctx);
            if (score > bestScore)
            {
                bestScore = score;
                best = c;
            }
        }

        return best;
    }

    internal readonly record struct SiteContext(
        int X,
        int Y,
        double Intensity,
        bool Urban,
        int Dominant,
        int Flat,
        int Water,
        int Rock,
        int Forest,
        int Grass,
        int Dry);

    private SiteContext BuildContext(int x, int y)
    {
        var intensity = AccumulateIntensity(x, y, out var dominant);

        var grid = Terrain.Grid;
        var cell = grid.CellOfTile(x, y);
        var slope = Terrain.SlopePercent[cell];
        var waterTiles = Siting.WaterDistanceTilesAt(x, y);

        var flat = Clamp(1000 - slope * 1000 / 21);
        var falloff = Options.WaterAffinityFalloffTiles;
        var water = 1000 * falloff / (falloff + Math.Min(waterTiles, 100_000));

        var material = Terrain.NaturalSubstrateAt(x, y);
        var rock = material is MaterialId.Rock or MaterialId.Scree ? 1000 : 0;

        var biome = Terrain.NaturalCoverAt(x, y);
        var forest = biome is BiomeId.BorealForest or BiomeId.TemperateForest ? 1000 : 0;
        var grass = biome is BiomeId.Grassland or BiomeId.Savanna ? 1000 : 0;
        var dry = biome is BiomeId.Desert or BiomeId.Steppe or BiomeId.Shrubland or BiomeId.DryGrass ? 1000 : 0;

        // §4's "is this urban at all" mask, jittered per tile so the swap is a ragged edge.
        var jitter = (Noise01(Seed, PassIds.LandUse, 0x0900, x, y) - 0.5) * 2.0;
        var masked = Math.Min(1.0, intensity) * 1000.0 + jitter * Options.UrbanMaskJitterPerMille;
        var urban = masked >= Options.UrbanMaskThresholdPerMille
                    && Terrain.WaterAt(x, y) == WaterClass.Dry
                    && slope <= 21;

        return new SiteContext(x, y, intensity, urban, dominant, flat, water, rock, forest, grass, dry);
    }

    internal double ClassScore(Zone zone, SiteContext ctx)
    {
        var p = ZoneClassProfile.For(zone);

        // §10: Nature is the default class — a flat baseline the mosaic has to beat. It is deliberately
        // high, because §13 wants 55–70 % of a credible map to be unclaimed country, not a mosaic carpet.
        if (zone == Zone.Nature)
            return (Options.NatureBaselinePerMille
                  + Options.NatureNoisePerMille * Noise01(Seed, PassIds.LandUse, (ushort)(0x0700 + p.NoiseSalt), ctx.X, ctx.Y)) / 1000.0;

        var site = Zones.IsUrban(zone) ? SiteProximity(zone, p, ctx) : MosaicField(p, ctx);
        // TerrainAffinity is already a [-1, 1] weighted match; no further scaling.
        var terrain = TerrainAffinity(p, ctx);
        var grad = BandShape(p, ctx.Intensity);
        var noise = Noise01(Seed, PassIds.LandUse, (ushort)(0x0700 + p.NoiseSalt), ctx.X, ctx.Y);

        return (p.SiteWeightPerMille * site
              + p.TerrainWeightPerMille * terrain
              + p.GradWeightPerMille * grad
              + p.NoiseWeightPerMille * noise) / 1000.0;
    }

    /// <summary>
    /// §2's <c>siteProximity</c> for an urban class: the class's own nuclei, each an anisotropic
    /// warped kernel. Two classes have different nucleus counts, radii and base angles (each drawn
    /// from the class's own salt), so their kernels peak in different places — this is the term that
    /// makes wedges cross instead of nesting.
    /// </summary>
    private double SiteProximity(Zone zone, ZoneClassProfile p, SiteContext ctx)
    {
        var settlements = Siting.Settlements;
        var best = 0.0;

        for (var si = 0; si < settlements.Length; si++)
        {
            var s = settlements[si];
            var reach = s.Radius * 4.0;
            var dx = ctx.X - s.X;
            var dy = ctx.Y - s.Y;
            if ((double)dx * dx + (double)dy * dy > reach * reach)
                continue;

            var scale = s.Radius * p.ScalePerMille / 1000.0;
            if (scale < 1)
                continue;

            var sigma = Sigma(s.Rank);
            for (var k = 0; k < p.NucleiCount; k++)
            {
                var (nx, ny, weight) = ClassNucleus(s, si, p, k);
                var d = WarpedDistance(s, si, nx, ny, ctx.X, ctx.Y);
                var v = weight * Math.Exp(-Math.Pow(d / scale, sigma));
                if (v > best)
                    best = v;
            }
        }

        return best;
    }

    private (double X, double Y, double Weight) ClassNucleus(SettlementRecord s, int settlementIndex, ZoneClassProfile p, int k)
    {
        if (k == 0)
            return (s.X, s.Y, 1.0);

        // Every (settlement, class) pair points its satellites in its own direction — the salt is the
        // class's, the coordinates are the settlement's, so no two classes share a wedge axis.
        var baseAngle = Math.Tau * WorldRandom.Positional01(
            Seed, PassIds.LandUse, (ushort)(0x0500 + p.NoiseSalt), s.X, s.Y);
        var jitter = WorldRandom.Positional01(Seed, PassIds.LandUse, (ushort)(0x0600 + p.NoiseSalt + k), s.X, s.Y);

        var theta = baseAngle + Math.Tau * k / p.NucleiCount + (jitter - 0.5) * 0.9;
        var dist = s.Radius * p.NucleusRadiusPerMille / 1000.0 * (0.75 + 0.5 * jitter);

        return (s.X + Math.Cos(theta) * dist, s.Y + Math.Sin(theta) * dist, 0.6 + 0.4 * jitter);
    }

    /// <summary>§9's rural mosaic: an independent low-frequency field per class, so the mosaic cells cross too.</summary>
    private double MosaicField(ZoneClassProfile p, SiteContext ctx) =>
        Fbm01(Seed, (uint)(0x0400 + p.NoiseSalt), ctx.X, ctx.Y, Options.MosaicWavelength, 2);

    /// <summary>
    /// The class's terrain match, as a <b>weighted average</b> of its coefficients over the terrain
    /// factors (each per mille, so the result is in [-1, 1] with 1.0 a perfect match). Averaging rather
    /// than summing matters: a sum lets a class with many coefficients score higher just by having more
    /// of them, which would make the argmax a popularity contest instead of a taste comparison.
    /// </summary>
    private static double TerrainAffinity(ZoneClassProfile p, SiteContext ctx)
    {
        long sum = p.FlatCoef * (long)ctx.Flat
                 + p.WaterCoef * (long)ctx.Water
                 + p.RockCoef * (long)ctx.Rock
                 + p.ForestCoef * (long)ctx.Forest
                 + p.GrassCoef * (long)ctx.Grass
                 + p.DryCoef * (long)ctx.Dry;

        var norm = Math.Abs(p.FlatCoef) + Math.Abs(p.WaterCoef) + Math.Abs(p.RockCoef)
                 + Math.Abs(p.ForestCoef) + Math.Abs(p.GrassCoef) + Math.Abs(p.DryCoef);

        return norm == 0 ? 0 : (double)sum / norm / 1000.0;
    }

    private static double BandShape(ZoneClassProfile p, double intensity)
    {
        if (p.BandWidthPerMille <= 0)
            return 0;
        var t = (intensity * 1000.0 - p.BandCenterPerMille) / p.BandWidthPerMille;
        return Math.Exp(-t * t);
    }

    private double AccumulateIntensity(int x, int y, out int dominant)
    {
        var settlements = Siting.Settlements;
        var total = 0.0;
        dominant = -1;
        var bestIntensity = 0.0;

        for (var si = 0; si < settlements.Length; si++)
        {
            var s = settlements[si];
            var reach = s.Radius * 4.0;
            var dx = x - s.X;
            var dy = y - s.Y;
            if ((double)dx * dx + (double)dy * dy > reach * reach)
                continue;

            var b = s.Radius * 0.53;
            var sigma = Sigma(s.Rank);
            var sum = 0.0;
            foreach (var n in s.Nuclei)
            {
                var d = WarpedDistance(s, si, s.X + n.OffsetX, s.Y + n.OffsetY, x, y);
                sum += n.Weight * Math.Exp(-Math.Pow(d / b, sigma));
            }

            total += sum;
            if (sum > bestIntensity)
            {
                bestIntensity = sum;
                dominant = si;
            }
        }

        return total;
    }

    private double WarpedDistance(SettlementRecord s, int settlementIndex, double nucleusX, double nucleusY, int x, int y)
    {
        var dx = x - nucleusX;
        var dy = y - nucleusY;

        var b = s.Radius * 0.53;
        var amp = Options.WarpPerMilleOfScale / 1000.0 * b;
        var wx = (Fbm01(Seed, (uint)(0x3000 + settlementIndex * 2), x, y, Options.WarpWavelength, 2) - 0.5) * 2.0;
        var wy = (Fbm01(Seed, (uint)(0x3000 + settlementIndex * 2 + 1), x, y, Options.WarpWavelength, 2) - 0.5) * 2.0;
        dx += amp * wx;
        dy += amp * wy;

        var cos = Math.Cos(-s.Angle);
        var sin = Math.Sin(-s.Angle);
        var rx = (dx * cos - dy * sin) / s.Aspect;
        var ry = dx * sin + dy * cos;
        return Math.Sqrt(rx * rx + ry * ry);
    }

    private double Sigma(Rank rank) =>
        rank >= Rank.Town ? Options.CitySigmaPerMille / 1000.0 : Options.VillageSigmaPerMille / 1000.0;

    /// <summary>
    /// §7's district vocabulary is per rank: a hamlet does not need a heavy-industry quarter, so the
    /// candidate set is narrowed by the dominant settlement's rank (the swap §0 endorses). Wider ranks
    /// see every urban class.
    /// </summary>
    private Zone[] AllowedUrban(int dominant)
    {
        if (dominant < 0)
            return Zones.Urban;

        return Siting.Settlements[dominant].Rank switch
        {
            >= Rank.City => Zones.Urban,
            Rank.Town => TownClasses,
            Rank.Village => VillageClasses,
            _ => HamletClasses
        };
    }

    private static readonly Zone[] HamletClasses =
        [Zone.Hamlet, Zone.ResidentialLow, Zone.Park];

    private static readonly Zone[] VillageClasses =
        [Zone.Hamlet, Zone.ResidentialLow, Zone.ResidentialMid, Zone.Park, Zone.Civic, Zone.IndustryLight];

    private static readonly Zone[] TownClasses =
    [
        Zone.ResidentialLow, Zone.ResidentialMid, Zone.ResidentialHigh, Zone.Core, Zone.Civic, Zone.Park,
        Zone.IndustryLight, Zone.IndustryHeavy, Zone.Quarry, Zone.Port
    ];

    private static double Noise01(ulong seed, PassId pass, ushort purpose, int x, int y) =>
        WorldRandom.Positional01(seed, pass, purpose, x, y);

    private static double Fbm01(ulong seed, uint channel, int x, int y, int wavelength, int octaves) =>
        FixedNoise.Fbm(seed, channel, FixedNoise.ToNormalized(x, wavelength), FixedNoise.ToNormalized(y, wavelength), octaves)
        / (double)FixedNoise.One;

    private static int Clamp(int value) => Math.Clamp(value, 0, 1000);

    /// <summary>
    /// The tile-scale edge warp: a smooth, seed-derived displacement field that a tile's class is looked
    /// up through. It is the whole of the "organic boundary" change — the block map underneath is
    /// untouched, so the manifest, the spec hash and every structural metric of the lattice are
    /// unchanged, and only the sampled tile class deforms.
    ///
    /// <para>
    /// It is pure in <c>(seed, world bounds, options)</c>: the field is <see cref="FixedNoise"/>'s
    /// integer fBm on fixed channels, evaluated once at the nodes of a coarse lattice and bilinearly
    /// interpolated per tile. Two octave pairs are summed — a coarse one (default 7 tiles over a
    /// 128-tile wavelength) that bends a whole district's edge, and a fine one (2 tiles over 32) that
    /// breaks a straight run — so the maximum displacement is about 9 tiles on a 32-tile block.
    /// </para>
    ///
    /// <para>
    /// The amplitude is deliberately small enough that the map is a <b>near-identity</b> warp: its
    /// gradient stays well below 1 everywhere (≈0.35 at the defaults), so it does not fold, and no
    /// zone can be torn into a disconnected island that the block map did not already have. Roads and
    /// lots therefore still resolve: a block's core still samples its own class, and its edge moves by
    /// a few tiles.
    /// </para>
    /// </summary>
    public sealed class ZoneWarp
    {
        /// <summary>Sub-tile resolution of the bilinear interpolation, as a power of two.</summary>
        private const int FractionBits = 8;

        private const int SubSteps = 1 << FractionBits;

        private const uint CoarseXChannel = 0x8100;
        private const uint CoarseYChannel = 0x8101;
        private const uint FineXChannel = 0x8200;
        private const uint FineYChannel = 0x8201;

        private readonly int minX;
        private readonly int minY;
        private readonly int maxX;
        private readonly int maxY;
        private readonly int nodeTiles;
        private readonly int nodesX;
        private readonly int nodesY;
        private readonly short[] offsetX;
        private readonly short[] offsetY;

        public ZoneWarp(ulong seed, MapBounds world, ZoneOptions options)
        {
            ArgumentNullException.ThrowIfNull(options);

            minX = world.MinX;
            minY = world.MinY;
            maxX = world.MaxX;
            maxY = world.MaxY;

            nodeTiles = Math.Max(1, options.ZoneWarpNodeTiles);

            // One extra node on each side: the last bilinear cell must still exist at MaxX/MaxY.
            nodesX = (maxX - minX) / nodeTiles + 2;
            nodesY = (maxY - minY) / nodeTiles + 2;

            offsetX = new short[nodesX * nodesY];
            offsetY = new short[nodesX * nodesY];

            for (var gy = 0; gy < nodesY; gy++)
            {
                var y = minY + gy * nodeTiles;
                for (var gx = 0; gx < nodesX; gx++)
                {
                    var x = minX + gx * nodeTiles;
                    var index = gy * nodesX + gx;

                    offsetX[index] = (short)(
                        Offset(seed, CoarseXChannel, x, y, options.ZoneWarpWavelength, options.ZoneWarpAmplitudeTiles, options.ZoneWarpGainPerMille)
                        + Offset(seed, FineXChannel, x, y, options.ZoneWarpFineWavelength, options.ZoneWarpFineAmplitudeTiles, options.ZoneWarpGainPerMille));

                    offsetY[index] = (short)(
                        Offset(seed, CoarseYChannel, x, y, options.ZoneWarpWavelength, options.ZoneWarpAmplitudeTiles, options.ZoneWarpGainPerMille)
                        + Offset(seed, FineYChannel, x, y, options.ZoneWarpFineWavelength, options.ZoneWarpFineAmplitudeTiles, options.ZoneWarpGainPerMille));
                }
            }
        }

        /// <summary>The displacement, in whole tiles, that the classifier applies at a tile.</summary>
        public (int X, int Y) OffsetAt(int tileX, int tileY)
        {
            var cx = Math.Clamp(tileX, minX, maxX);
            var cy = Math.Clamp(tileY, minY, maxY);

            var gx = Math.Min((cx - minX) / nodeTiles, nodesX - 2);
            var gy = Math.Min((cy - minY) / nodeTiles, nodesY - 2);

            var fx = ((cx - minX) - gx * nodeTiles) * SubSteps / nodeTiles;
            var fy = ((cy - minY) - gy * nodeTiles) * SubSteps / nodeTiles;

            var i00 = gy * nodesX + gx;
            var i10 = i00 + 1;
            var i01 = i00 + nodesX;
            var i11 = i01 + 1;

            return (
                Bilerp(offsetX[i00], offsetX[i10], offsetX[i01], offsetX[i11], fx, fy),
                Bilerp(offsetY[i00], offsetY[i10], offsetY[i01], offsetY[i11], fx, fy));
        }

        private static int Bilerp(int v00, int v10, int v01, int v11, int fx, int fy)
        {
            var sx = SubSteps - fx;
            var sy = SubSteps - fy;
            var top = v00 * sx + v10 * fx;
            var bottom = v01 * sx + v11 * fx;
            return (top * sy + bottom * fy) / (SubSteps * SubSteps);
        }

        /// <summary>
        /// One octave-pair displacement in tiles: integer fBm in 16.16, stretched about its mean by
        /// <paramref name="gainPerMille"/>, clipped to the amplitude and scaled to <c>±amplitudeTiles</c>.
        /// Integer arithmetic throughout, so the field is bit-identical on every runtime and CPU.
        /// </summary>
        private static int Offset(ulong seed, uint channel, int x, int y, int wavelength, int amplitudeTiles, int gainPerMille)
        {
            if (wavelength <= 0 || amplitudeTiles <= 0)
                return 0;

            var v = FixedNoise.Fbm(
                seed,
                channel,
                FixedNoise.ToNormalized(x, wavelength),
                FixedNoise.ToNormalized(y, wavelength),
                2);

            var half = FixedNoise.One / 2L;
            var stretched = Math.Clamp((v - half) * gainPerMille / 1000L, -half, half);

            return (int)(stretched * (2L * amplitudeTiles) / FixedNoise.One);
        }
    }

    private static int FloorDiv(int value, int divisor)
    {
        var q = value / divisor;
        if (value % divisor != 0 && (value < 0) != (divisor < 0))
            q--;
        return q;
    }
}
