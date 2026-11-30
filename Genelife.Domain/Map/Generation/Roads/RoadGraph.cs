namespace Genelife.Map.Generation.Roads;

/// <summary>The axis a straight road band runs along (§2.1).</summary>
public enum RoadOrientation : byte
{
    /// <summary>Spans columns, fixed row range: <c>rows [y, y+h), cols [x0, x1]</c>.</summary>
    Horizontal = 0,

    /// <summary>Spans rows, fixed column range: <c>cols [x, x+w), rows [y0, y1]</c>.</summary>
    Vertical = 1
}

/// <summary>
/// A road segment is a <b>band</b>: a rectangle spanning exactly one axis (§2.1). The band is the
/// rasteriser's unit, and it is why junctions need no special code — the intersection of two
/// perpendicular bands is automatically a <c>wA × wB</c> rectangle, so bands union correctly by
/// construction.
///
/// <para>
/// A boulevard is one band with a non-zero <see cref="MedianWidth"/>: the middle strip is painted
/// non-road, except inside a junction box (§5). <see cref="MedianWidth"/> is 0 for a single
/// carriageway.
/// </para>
/// </summary>
public readonly record struct RoadBand(
    RoadOrientation Orientation,
    RoadClass Class,
    int MinX,
    int MinY,
    int MaxX,
    int MaxY,
    int MedianWidth = 0)
{
    /// <summary>The band's width across its axis — 2, 6, 12, 20 or 32 tiles (§1).</summary>
    public int Width => Orientation == RoadOrientation.Horizontal ? MaxY - MinY + 1 : MaxX - MinX + 1;

    /// <summary>The band's length along its axis.</summary>
    public int Length => Orientation == RoadOrientation.Horizontal ? MaxX - MinX + 1 : MaxY - MinY + 1;

    public bool HasMedian => MedianWidth >= 2;

    public bool Contains(int x, int y) => x >= MinX && x <= MaxX && y >= MinY && y <= MaxY;

    /// <summary>
    /// The median strip inside a band (empty when <see cref="HasMedian"/> is false): the central
    /// <see cref="MedianWidth"/> tiles across the axis.
    /// </summary>
    public RoadBand MedianBand()
    {
        if (!HasMedian)
            return default;

        var pad = (Width - MedianWidth) / 2;
        return Orientation == RoadOrientation.Horizontal
            ? this with { MinY = MinY + pad, MaxY = MinY + pad + MedianWidth - 1 }
            : this with { MinX = MinX + pad, MaxX = MinX + pad + MedianWidth - 1 };
    }

    /// <summary>
    /// A band drawn between two lattice points on a cardinal axis. Throws on a non-cardinal
    /// request, mirroring <see cref="RoadGraph.AddEdge"/>: cardinal-only is enforced where geometry
    /// is created, not where it is drawn (§3).
    /// </summary>
    public static RoadBand Between(int x1, int y1, int x2, int y2, RoadClass roadClass, int median = 0)
    {
        if (x1 != x2 && y1 != y2)
            throw new ArgumentException("Non-cardinal road segment: a band spans exactly one axis (§2.1).");

        var width = RoadWidths.Of(roadClass);
        if (x1 == x2)
        {
            // Vertical: the two points are the ends; widen across x, centred on the axis column.
            var half = width / 2;
            var minY = Math.Min(y1, y2);
            var maxY = Math.Max(y1, y2);
            return new RoadBand(RoadOrientation.Vertical, roadClass, x1 - half, minY, x1 - half + width - 1, maxY, median);
        }

        var halfY = width / 2;
        var minX = Math.Min(x1, x2);
        var maxX = Math.Max(x1, x2);
        return new RoadBand(RoadOrientation.Horizontal, roadClass, minX, y1 - halfY, maxX, y1 - halfY + width - 1, median);
    }
}

/// <summary>A lattice-snapped node of the road graph (§3, Option C).</summary>
public readonly record struct RoadNode(int Id, int X, int Y);

/// <summary>
/// One graph edge: a straight cardinal road between two nodes, carrying its class and (for a
/// boulevard pair) its median width — the study's own <c>RoadEdge</c> (§3, Option C).
/// </summary>
public readonly record struct RoadEdge(int A, int B, RoadClass Class, int MedianWidth, bool OneWay);

/// <summary>
/// The road <b>graph</b> is the authority of §3 (Option C); the tile mask is a derived cache. The
/// graph gives junction detection (node degree), class attribution at junctions (<c>max</c> of the
/// incident classes), routing weights, and a place to hang median and one-way state.
///
/// <para>
/// The cardinal-only rule is enforced at insert time, not at draw time (§3): a diagonal edge throws
/// here, so no oblique geometry can ever reach the rasteriser.
/// </para>
/// </summary>
public sealed class RoadGraph
{
    private readonly List<RoadNode> nodes = new();
    private readonly List<RoadEdge> edges = new();

    public IReadOnlyList<RoadNode> Nodes => nodes;

    public IReadOnlyList<RoadEdge> Edges => edges;

    public int AddNode(int x, int y)
    {
        var id = nodes.Count;
        nodes.Add(new RoadNode(id, x, y));
        return id;
    }

    /// <summary>
    /// Adds a cardinal edge. A non-cardinal segment throws — the rule is enforced at insertion
    /// (§3), which is what makes "every segment spans exactly one axis" a graph invariant rather
    /// than a rendering hope.
    /// </summary>
    public int AddEdge(int a, int b, RoadClass roadClass, int median = 0)
    {
        if (a < 0 || a >= nodes.Count)
            throw new ArgumentOutOfRangeException(nameof(a), a, "No such node a.");
        if (b < 0 || b >= nodes.Count)
            throw new ArgumentOutOfRangeException(nameof(b), b, "No such node b.");

        var na = nodes[a];
        var nb = nodes[b];
        if (na.X != nb.X && na.Y != nb.Y)
            throw new ArgumentException("Non-cardinal road segment: an edge spans exactly one axis (§3).");

        var width = RoadWidths.Of(roadClass);
        if (median != 0 && (median < 2 || median % 2 != 0 || median >= width))
            throw new ArgumentException(
                $"Median width {median} is not a legal even value inside a {width}-tile band (§5).");

        edges.Add(new RoadEdge(a, b, roadClass, median, false));
        return edges.Count - 1;
    }

    /// <summary>The class a junction takes: the <c>max</c> of the incident classes (§3).</summary>
    public RoadClass ClassAtJunction(int nodeId)
    {
        var best = RoadClass.Lane;
        var seen = false;
        foreach (var edge in edges)
        {
            if (edge.A != nodeId && edge.B != nodeId)
                continue;
            if (!seen || edge.Class > best)
            {
                best = edge.Class;
                seen = true;
            }
        }

        return best;
    }
}
