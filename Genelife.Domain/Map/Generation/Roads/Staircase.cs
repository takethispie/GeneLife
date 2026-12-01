namespace Genelife.Map.Generation.Roads;

/// <summary>
/// The generator's parameters, reconciled in
/// <c>docs/research/world-generation/README.md</c> §4 and
/// <c>03-roads-rectilinear/</c> §6, §8. Every value is a study number, not a taste knob: the pitches
/// are Scheme B, the jitter is §6.1's ±10–15 %, and the clearance is §2.4(d)'s "minimum separation
/// between parallel bands" (≥ 2 free tiles; ≥ 4 in practice so a building footprint fits).
/// </summary>
public sealed record RoadOptions
{
    public static RoadOptions Default { get; } = new();

    /// <summary>§8 Scheme B: local block pitch, blocks ≈ 90 tiles.</summary>
    public int LocalPitch { get; init; } = 96;

    /// <summary>§8 Scheme B: collector pitch.</summary>
    public int CollectorPitch { get; init; } = 384;

    /// <summary>§6.1: jitter each corridor position by ±this per-mille of its pitch.</summary>
    public int JitterPerMille { get; init; } = 120;

    /// <summary>
    /// §2.4(d): minimum free tiles between two parallel bands. 4 is the practical value (a building
    /// footprint must fit); 2 is the hard floor a 1-tile slot violates.
    /// </summary>
    public int MinClearanceTiles { get; init; } = 4;

    /// <summary>How many of the longest settlement-MST edges are drawn as <see cref="RoadClass.Highway"/> (§12.4).</summary>
    public int HighwayCount { get; init; } = 2;

    /// <summary>
    /// §12.4 step 4: extra long, non-crossing settlement-pair links kept as chords on top of the MST,
    /// so the highway graph is near-planar (a tree plus a bounded number of chords) rather than a mesh.
    /// </summary>
    public int HighwayExtraLinks { get; init; } = 1;

    /// <summary>§12.5: at most this many boulevard edges (the longest landmark-tree edges).</summary>
    public int BoulevardMax { get; init; } = 5;

    /// <summary>§12.5: a kept boulevard must span at least this many tiles — a boulevard is a prominent line, not a stub.</summary>
    public int BoulevardMinLengthTiles { get; init; } = 1200;

    /// <summary>§12.5: a settlement nucleus is a landmark at or above this weight.</summary>
    public float LandmarkNucleusMinWeight { get; init; } = 0.5f;

    /// <summary>§12.5: a Core / Civic / Port block cluster is a landmark at or above this many blocks.</summary>
    public int LandmarkClusterMinBlocks { get; init; } = 6;

    /// <summary>
    /// How many of the largest settlements the trunk routes connect. The trunk network is a tree over
    /// these (nearest-neighbour growth), so it is long-range and connected without being a lattice and
    /// without a centre. Everything smaller keeps only its district streets.
    /// </summary>
    public int TrunkSettlementCount { get; init; } = 10;

    /// <summary>The planted median width of a boulevard, in tiles (§5: 12 + 8 + 12).</summary>
    public int BoulevardMedianWidth { get; init; } = 8;

    /// <summary>How many oblique-intent staircase lanes to build (§7), for the settlements still unserved.</summary>
    public int StaircaseCount { get; init; } = 3;

    /// <summary>§7: staircase steps are 1–2× the road width; this multiplier picks the run length.</summary>
    public int StaircaseStepMultiplier { get; init; } = 2;

    /// <summary>Coarse stride (tiles) used to test whether a corridor passes through settled land.</summary>
    public int UrbanProbeStride { get; init; } = 8;
}

/// <summary>
/// The staircase planner of §7 — the only way to draw an oblique line with cardinal art. A width-<c>w</c>
/// band at angle θ, rasterised as a staircase, occupies a perpendicular band of
/// <c>w·(|cos θ| + |sin θ|)</c>, so a 2-wide lane at 45° renders ≈ 2.8 tiles thick. The rules it
/// enforces:
/// <list type="bullet">
/// <item><description>Never staircase a wide road — class ≤ <see cref="RoadClass.Local"/> (width ≤ 6).</description></item>
/// <item><description>Steps of 1–2× the road width, so the sawtooth is legible, not per-tile noise.</description></item>
/// <item><description>Every corner overlaps in both axes: the terminating run is extended by
/// <c>w − 1</c> past the corner, without which the corner is a 1-tile throat (W4).</description></item>
/// </list>
/// </summary>
public static class Staircase
{
    /// <summary>
    /// Plans a cardinal staircase of bands between two lattice points. Throws for a class wider than
    /// local — a 20-wide arterial on a staircase is unreadable (§7).
    /// </summary>
    public static List<RoadBand> Plan(int x1, int y1, int x2, int y2, RoadClass roadClass, int stepMultiplier = 2)
    {
        if (roadClass > RoadClass.Local)
            throw new ArgumentException($"Staircases are restricted to class ≤ Local (§7); got {roadClass}.", nameof(roadClass));

        var width = RoadWidths.Of(roadClass);
        var step = Math.Max(width, width * Math.Max(1, stepMultiplier));

        var vertices = BuildVertices(x1, y1, x2, y2, step);
        var bands = new List<RoadBand>(vertices.Count);
        for (var i = 0; i + 1 < vertices.Count; i++)
        {
            var (ax, ay) = vertices[i];
            var (bx, by) = vertices[i + 1];

            // Extend the terminating run by w-1 past the corner so this band and the next overlap
            // by at least w in both axes; otherwise the corner is a 1-tile throat (W4, §7).
            var extend = i + 2 < vertices.Count ? width - 1 : 0;
            if (ax == bx)
            {
                var dir = Math.Sign(by - ay);
                bands.Add(RoadBand.Between(ax, ay, ax, by + dir * extend, roadClass));
            }
            else
            {
                var dir = Math.Sign(bx - ax);
                bands.Add(RoadBand.Between(ax, ay, bx + dir * extend, ay, roadClass));
            }
        }

        return bands;
    }

    private static List<(int X, int Y)> BuildVertices(int x1, int y1, int x2, int y2, int step)
    {
        var vertices = new List<(int X, int Y)> { (x1, y1) };
        var x = x1;
        var y = y1;

        // Alternate the axis each move, always travelling toward the goal, so the path is a
        // staircase of runs and never a diagonal. Keep run ≈ rise by preferring the axis with the
        // larger remaining distance.
        var horizontal = Math.Abs(x2 - x1) >= Math.Abs(y2 - y1);
        var guard = 0;
        while ((x != x2 || y != y2) && guard++ < 100_000)
        {
            if (horizontal && x != x2)
            {
                x += Math.Sign(x2 - x) * Math.Min(step, Math.Abs(x2 - x));
                vertices.Add((x, y));
            }
            else if (!horizontal && y != y2)
            {
                y += Math.Sign(y2 - y) * Math.Min(step, Math.Abs(y2 - y));
                vertices.Add((x, y));
            }
            else if (x != x2)
            {
                x += Math.Sign(x2 - x) * Math.Min(step, Math.Abs(x2 - x));
                vertices.Add((x, y));
            }
            else if (y != y2)
            {
                y += Math.Sign(y2 - y) * Math.Min(step, Math.Abs(y2 - y));
                vertices.Add((x, y));
            }

            horizontal = !horizontal;
        }

        return vertices;
    }
}
