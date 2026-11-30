using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Zoning;
using SettlementRecord = Genelife.Map.Generation.Settlement.Settlement;

namespace Genelife.Map.Generation.Roads;

/// <summary>
/// Pass 8 — the hierarchical road network of
/// <c>docs/research/world-generation/03-roads-rectilinear/README.md</c> §6, §8.
///
/// <para>
/// The generator is §6.1's <b>hierarchical jittered grid</b>: per-axis corridor lists at three pitches
/// (Scheme B — local 96, collector 384, arterial 768–800), each line jittered by ±12 % of its pitch
/// and emitted only where it runs through settled land, so the network is confined to the settlements
/// and the countryside stays roadless (a §7 measurement). Corridors are drawn as <b>bands</b> (§2.1),
/// never as thickened centre lines — band union is what makes junctions correct by construction.
/// </para>
///
/// <para>
/// On top of the grid: inter-settlement <b>boulevards</b> (§5, two carriageways with an excepted
/// median) and oblique-intent <b>staircase lanes</b> (§7). Every random draw is the positional hash
/// <c>Hash(seed, P8, purpose, axis, position)</c>, so the network is a pure function of
/// <c>(land use, seed, options)</c> and reproduces byte-identically.
/// </para>
/// </summary>
public static class RoadNetworkBuilder
{
    private const ushort JitterArterial = 0x10;
    private const ushort JitterCollector = 0x11;
    private const ushort JitterLocal = 0x12;

    public static RoadNetworkModel Build(LandUseModel landUse, ulong seed, RoadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(landUse);
        options ??= RoadOptions.Default;

        var world = landUse.Siting.Terrain.Grid.World;
        var bands = new List<RoadBand>();

        BuildGrid(landUse, seed, options, world, bands);
        BuildBoulevards(landUse, seed, options, world, bands);
        BuildStaircases(landUse, seed, options, world, bands);

        bands = Clip(bands, world);
        var (junctions, vOf, hOf) = BuildJunctions(bands, world);
        var graph = BuildGraph(bands, junctions, vOf, hOf);

        return new RoadNetworkModel(world, graph, bands, junctions);
    }

    // ── §6.1 hierarchical jittered grid ──────────────────────────────────────

    private static void BuildGrid(
        LandUseModel landUse,
        ulong seed,
        RoadOptions options,
        MapBounds world,
        List<RoadBand> bands)
    {
        var layers = new (int Pitch, int Offset, RoadClass Class, ushort Salt)[]
        {
            (options.ArterialPitch, options.ArterialPitch / 2, RoadClass.Arterial, JitterArterial),
            (options.CollectorPitch, options.CollectorPitch / 2, RoadClass.Collector, JitterCollector),
            (options.LocalPitch, options.LocalPitch / 2, RoadClass.Local, JitterLocal)
        };

        // Per-axis corridors already emitted, so a new one cannot sit close enough to leave a 1-tile
        // slot between two parallel bands (§2.4 d): centre distance must exceed (wA+wB)/2 + clearance.
        var vertical = new List<(int Pos, int Width)>();
        var horizontal = new List<(int Pos, int Width)>();

        foreach (var (pitch, offset, roadClass, salt) in layers)
        {
            var width = RoadWidths.Of(roadClass);

            // Corridor positions run across the world's own coordinate range (bounds are centred, so
            // they start negative). The half-pitch offset interleaves the layers so a collector never
            // lands exactly on a local line.
            for (var c = world.MinX + offset; c <= world.MaxX; c += pitch)
            {
                var jitterRange = (int)Math.Round(pitch * options.JitterPerMille / 1000.0);

                foreach (var (orientation, occupied) in new[]
                         {
                             (RoadOrientation.Vertical, vertical),
                             (RoadOrientation.Horizontal, horizontal)
                         })
                {
                    var axis = orientation == RoadOrientation.Vertical ? 0 : 1;
                    var draw = (int)Math.Round(
                        (WorldRandom.Positional01(seed, PassIds.RoadNetwork, salt, axis, c) - 0.5) * 2.0 * jitterRange);
                    var pos = c + draw;
                    if (orientation == RoadOrientation.Vertical && !FitsRange(pos, width, world.MinX, world.MaxX))
                        continue;
                    if (orientation == RoadOrientation.Horizontal && !FitsRange(pos, width, world.MinY, world.MaxY))
                        continue;

                    if (TooClose(pos, width, occupied, options.MinClearanceTiles))
                        continue;

                    var runs = UrbanRuns(landUse, orientation, pos, options, world);
                    if (runs.Count == 0)
                        continue;

                    occupied.Add((pos, width));
                    foreach (var (start, end) in runs)
                        bands.Add(MakeBand(orientation, pos, width, roadClass, start, end, world));
                }
            }
        }
    }

    /// <summary>Contiguous runs (along the perpendicular axis) where the corridor passes through settled land.</summary>
    private static List<(int Start, int End)> UrbanRuns(
        LandUseModel landUse,
        RoadOrientation orientation,
        int pos,
        RoadOptions options,
        MapBounds world)
    {
        var runs = new List<(int Start, int End)>();
        var min = orientation == RoadOrientation.Vertical ? world.MinY : world.MinX;
        var max = orientation == RoadOrientation.Vertical ? world.MaxY : world.MaxX;
        var stride = Math.Max(1, options.UrbanProbeStride);

        var runStart = int.MinValue;
        for (var a = min; a <= max; a += stride)
        {
            var urban = orientation == RoadOrientation.Vertical
                ? Zones.IsUrban(landUse.ClassifyAt(pos, a))
                : Zones.IsUrban(landUse.ClassifyAt(a, pos));

            if (urban)
            {
                if (runStart == int.MinValue)
                    runStart = a;
            }
            else if (runStart != int.MinValue)
            {
                runs.Add((runStart, Math.Min(a - 1, max)));
                runStart = int.MinValue;
            }
        }

        if (runStart != int.MinValue)
            runs.Add((runStart, max));

        return runs;
    }

    // ── §5 boulevards: two carriageways plus an excepted median ───────────────

    private static void BuildBoulevards(
        LandUseModel landUse,
        ulong seed,
        RoadOptions options,
        MapBounds world,
        List<RoadBand> bands)
    {
        var settlements = landUse.Siting.Settlements;
        if (settlements.Length < 2 || options.BoulevardCount <= 0)
            return;

        var ordered = OrderBySize(settlements);
        var city = ordered[0];
        var count = Math.Min(options.BoulevardCount, ordered.Length - 1);

        for (var i = 1; i <= count; i++)
        {
            var town = ordered[i];

            // An L-route in two cardinal bands (a real boulevard is not diagonal, §2.1). The corner is
            // a perpendicular pair, so it becomes an exact junction box with the median reopened.
            var midX = town.X;
            var midY = city.Y;
            if (midX == city.X || midY == town.Y)
            {
                // Already axis-aligned; a single straight band.
                if (midX != city.X)
                    bands.Add(RoadBand.Between(city.X, city.Y, midX, midY, RoadClass.Boulevard, 8));
                else
                    bands.Add(RoadBand.Between(town.X, town.Y, town.X, city.Y, RoadClass.Boulevard, 8));
                continue;
            }

            bands.Add(RoadBand.Between(city.X, city.Y, midX, midY, RoadClass.Boulevard, 8));
            bands.Add(RoadBand.Between(midX, midY, midX, town.Y, RoadClass.Boulevard, 8));
        }
    }

    /// <summary>Sorts settlements largest-first, ties broken by coordinate — a deterministic total order.</summary>
    private static SettlementRecord[] OrderBySize(SettlementRecord[] settlements)
    {
        var copy = (SettlementRecord[])settlements.Clone();
        Array.Sort(copy, (a, b) =>
        {
            var byRadius = b.Radius.CompareTo(a.Radius);
            if (byRadius != 0)
                return byRadius;
            var byY = a.Y.CompareTo(b.Y);
            return byY != 0 ? byY : a.X.CompareTo(b.X);
        });
        return copy;
    }

    // ── §7 oblique intent as a staircase of cardinal runs ────────────────────

    private static void BuildStaircases(
        LandUseModel landUse,
        ulong seed,
        RoadOptions options,
        MapBounds world,
        List<RoadBand> bands)
    {
        var settlements = landUse.Siting.Settlements;
        if (settlements.Length < 2 || options.StaircaseCount <= 0)
            return;

        var ordered = OrderBySize(settlements);
        // Skip the settlements already served by a boulevard; give the next few a staircase lane.
        var start = Math.Min(ordered.Length - 1, options.BoulevardCount + 1);
        var count = Math.Min(options.StaircaseCount, ordered.Length - start);

        for (var i = 0; i < count; i++)
        {
            var s = ordered[start + i];
            var target = FindGridTarget(bands, s.X, s.Y);
            if (target is null)
                continue;

            var (tx, ty) = target.Value;
            var plan = Staircase.Plan(s.X, s.Y, tx, ty, RoadClass.Local, options.StaircaseStepMultiplier);
            bands.AddRange(plan);
        }
    }

    /// <summary>The nearest point on an existing band's centreline — where a staircase merges into the grid.</summary>
    private static (int X, int Y)? FindGridTarget(List<RoadBand> bands, int x, int y)
    {
        long best = long.MaxValue;
        (int X, int Y)? target = null;

        foreach (var band in bands)
        {
            var cx = (band.MinX + band.MaxX) / 2;
            var cy = (band.MinY + band.MaxY) / 2;
            var px = band.Orientation == RoadOrientation.Vertical ? cx : Math.Clamp(x, band.MinX, band.MaxX);
            var py = band.Orientation == RoadOrientation.Vertical ? Math.Clamp(y, band.MinY, band.MaxY) : cy;

            var d = (long)(px - x) * (px - x) + (long)(py - y) * (py - y);
            if (d < best)
            {
                best = d;
                target = (px, py);
            }
        }

        return target;
    }

    // ── geometry helpers ─────────────────────────────────────────────────────

    private static RoadBand MakeBand(
        RoadOrientation orientation,
        int pos,
        int width,
        RoadClass roadClass,
        int start,
        int end,
        MapBounds world)
    {
        var margin = width;
        var lo = Math.Max(start - margin, orientation == RoadOrientation.Vertical ? world.MinY : world.MinX);
        var hi = Math.Min(end + margin, orientation == RoadOrientation.Vertical ? world.MaxY : world.MaxX);

        if (orientation == RoadOrientation.Vertical)
            return new RoadBand(RoadOrientation.Vertical, roadClass, pos - width / 2, lo, pos - width / 2 + width - 1, hi);

        return new RoadBand(RoadOrientation.Horizontal, roadClass, lo, pos - width / 2, hi, pos - width / 2 + width - 1);
    }

    private static List<RoadBand> Clip(List<RoadBand> bands, MapBounds world)
    {
        var clipped = new List<RoadBand>(bands.Count);
        foreach (var band in bands)
        {
            var b = band with
            {
                MinX = Math.Max(band.MinX, world.MinX),
                MinY = Math.Max(band.MinY, world.MinY),
                MaxX = Math.Min(band.MaxX, world.MaxX),
                MaxY = Math.Min(band.MaxY, world.MaxY)
            };

            if (b.MaxX < b.MinX || b.MaxY < b.MinY)
                continue;
            if (b.Width < RoadWidths.MinimumTiles)
                continue;

            clipped.Add(b);
        }

        return clipped;
    }

    /// <summary>
    /// Every genuine crossing of a vertical and a horizontal band is a junction box of exactly
    /// <c>wVertical × wHorizontal</c> (§2.1). "Genuine" means each band's centreline falls inside the
    /// other band, so a band that merely passes nearby creates no junction.
    /// </summary>
    private static (List<JunctionBox> Boxes, List<int> V, List<int> H) BuildJunctions(List<RoadBand> bands, MapBounds world)
    {
        var boxes = new List<JunctionBox>();
        var vOf = new List<int>();
        var hOf = new List<int>();

        for (var vi = 0; vi < bands.Count; vi++)
        {
            var v = bands[vi];
            if (v.Orientation != RoadOrientation.Vertical)
                continue;

            var vcx = (v.MinX + v.MaxX) / 2;
            var wv = RoadWidths.Of(v.Class);

            for (var hi = 0; hi < bands.Count; hi++)
            {
                var h = bands[hi];
                if (h.Orientation != RoadOrientation.Horizontal)
                    continue;

                var hcy = (h.MinY + h.MaxY) / 2;
                var wh = RoadWidths.Of(h.Class);

                // The crossing must be real: each centreline inside the other band's span.
                if (v.MinY > hcy || v.MaxY < hcy || h.MinX > vcx || h.MaxX < vcx)
                    continue;

                var minX = vcx - wv / 2;
                var minY = hcy - wh / 2;
                boxes.Add(new JunctionBox(minX, minY, minX + wv - 1, minY + wh - 1, v.Class, h.Class));
                vOf.Add(vi);
                hOf.Add(hi);
            }
        }

        return (boxes, vOf, hOf);
    }

    private static RoadGraph BuildGraph(
        List<RoadBand> bands,
        List<JunctionBox> junctions,
        List<int> vOf,
        List<int> hOf)
    {
        var graph = new RoadGraph();
        var nodeId = new Dictionary<(int X, int Y), int>();
        var linked = new HashSet<(int A, int B)>();

        int NodeAt(int x, int y)
        {
            if (nodeId.TryGetValue((x, y), out var id))
                return id;
            id = graph.AddNode(x, y);
            nodeId[(x, y)] = id;
            return id;
        }

        // Each junction is a node at the crossing centre; record which bands meet there.
        var crossingsByBand = new Dictionary<int, List<(int Along, int X, int Y)>>();
        for (var i = 0; i < junctions.Count; i++)
        {
            var box = junctions[i];
            var cx = (box.MinX + box.MaxX) / 2;
            var cy = (box.MinY + box.MaxY) / 2;

            Add(crossingsByBand, vOf[i], (cy, cx, cy));
            Add(crossingsByBand, hOf[i], (cx, cx, cy));
        }

        for (var bi = 0; bi < bands.Count; bi++)
        {
            var band = bands[bi];
            if (!crossingsByBand.TryGetValue(bi, out var crossings))
                continue;

            crossings.Sort((a, b) => a.Along.CompareTo(b.Along));
            for (var i = 0; i + 1 < crossings.Count; i++)
            {
                var a = NodeAt(crossings[i].X, crossings[i].Y);
                var b = NodeAt(crossings[i + 1].X, crossings[i + 1].Y);
                if (a == b)
                    continue;

                var key = a < b ? (a, b) : (b, a);
                if (linked.Add(key))
                    graph.AddEdge(a, b, band.Class, band.MedianWidth);
            }
        }

        return graph;
    }

    private static void Add(Dictionary<int, List<(int Along, int X, int Y)>> map, int key, (int Along, int X, int Y) value)
    {
        if (!map.TryGetValue(key, out var list))
        {
            list = new List<(int, int, int)>();
            map[key] = list;
        }

        list.Add(value);
    }

    private static bool TooClose(int pos, int width, List<(int Pos, int Width)> occupied, int clearance)
    {
        foreach (var (otherPos, otherWidth) in occupied)
        {
            var minCentre = (width + otherWidth) / 2 + clearance;
            if (Math.Abs(pos - otherPos) < minCentre)
                return true;
        }

        return false;
    }

    private static bool FitsRange(int pos, int width, int min, int max)
    {
        var lo = pos - width / 2;
        var hi = lo + width - 1;
        return lo >= min && hi <= max;
    }
}
