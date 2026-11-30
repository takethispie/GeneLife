namespace Genelife.Map.Generation.Raster;

/// <summary>
/// Chaikin corner-cutting on a river centreline — the first of the two bank
/// smoothing stages (<c>docs/research/world-generation/README.md</c> §10.2:
/// "before rasterising — smooth the bank curve"). Each segment is replaced by
/// its two quarter points, so a staircase polyline becomes a curve whose
/// tangents vary; endpoints are preserved so the river still starts at its
/// source and ends at its mouth/confluence.
/// </summary>
public static class ChaikinSmoother
{
    /// <summary>
    /// Runs <paramref name="iterations"/> corner-cutting passes. One iteration is
    /// the study's default; two are allowed when a reach is especially stepped.
    /// </summary>
    public static IReadOnlyList<RiverPoint> Smooth(IReadOnlyList<RiverPoint> points, int iterations)
    {
        ArgumentNullException.ThrowIfNull(points);
        if (iterations <= 0 || points.Count < 3)
            return points;

        var current = points;
        for (var iteration = 0; iteration < iterations; iteration++)
        {
            var next = new List<RiverPoint>((current.Count - 1) * 2 + 2)
            {
                current[0],
            };

            for (var i = 0; i < current.Count - 1; i++)
            {
                var a = current[i];
                var b = current[i + 1];
                next.Add(Lerp(a, b, 0.25));
                next.Add(Lerp(a, b, 0.75));
            }

            next.Add(current[^1]);
            current = next;
        }

        return current;
    }

    private static RiverPoint Lerp(RiverPoint a, RiverPoint b, double t) =>
        new(
            a.X + (b.X - a.X) * t,
            a.Y + (b.Y - a.Y) * t,
            a.Width + (b.Width - a.Width) * t);
}
