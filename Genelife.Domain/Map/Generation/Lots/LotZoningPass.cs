using Genelife.Map.Generation.Zoning;

namespace Genelife.Map.Generation.Lots;

/// <summary>
/// P6 "lots and zoning" of
/// <c>docs/research/world-generation/04-minecraft-style-pipeline/README.md</c> §4 — the pass that
/// gives every lot its <see cref="MapZone"/> by <b>projecting the pipeline's argmax land use</b>
/// (world-generation pass 7, <see cref="LandUseModel"/>) onto the lot layer.
///
/// <para>
/// The study's P6 is specified as a chunk-tier pass because its lots are the regions between
/// roads. The production lot layer is not a per-tile layer: it is the world-level
/// <see cref="MapLot"/> lattice that <c>MapGenerator.BuildLots</c> has always built (P6's road
/// geometry exists — <c>RoadNetworkModel</c> — but the lot tier has no chunk contract yet). The
/// pass is therefore world-level: it reads the pipeline's immutable land-use model and writes the
/// lot list, exactly as <c>MapGenerator</c> used to do with its concentric ring rule.
/// </para>
///
/// <para>
/// <b>What changed.</b> The ring rule assigned a lot's class from its distance to the world
/// centre, so a 16 km world was one city in rings. The projection assigns it from <i>where the
/// settlement graph put it</i>: the pipeline's argmax crosses independent per-class fields, so
/// districts come out as wedges, pockets and peninsulas and a class can appear twice in one city.
/// </para>
///
/// <para>
/// <b>The class floor (the consumer-contract change).</b> Two facts force a floor. First, the
/// pipeline's land-use vocabulary and the map's placement vocabulary do not line up: a building
/// of kind K may only be placed on a K or <see cref="MapZone.Mixed"/> lot
/// (<see cref="WorldMap.CanPlace"/>), so losing <see cref="MapZone.Commercial"/>,
/// <see cref="MapZone.Civic"/>, <see cref="MapZone.Education"/> or <see cref="MapZone.Mixed"/>
/// outright makes offices, schools and shelters unplaceable. Second, below the product extent the
/// pipeline's argmax is itself degenerate — measured at 512² seed 31 it is <see cref="Zone.Port"/>
/// 188 + <see cref="Zone.IndustryLight"/> 176 of 400 lots, and at 256² seed 1 it is
/// <see cref="Zone.Port"/> 96 of 100 — so a pure projection starves the world of buildable lots
/// and even a shipped, populated world (256², the population default) stops placing its houses.
/// </para>
///
/// <para>
/// The floor therefore keeps the map's <b>design proportions</b> among the settled lots
/// (<see cref="MapGenerationOptions"/>'s per-class percentages), while the pipeline still decides
/// <i>which</i> lots are settled (its argmax urban mask) and <i>how the classes are arranged</i>
/// inside that mask (each class keeps the lots where the pipeline's own field for it is
/// strongest, <see cref="MapZoneProjection.ScoreAt"/> — never a ring). A class already above its
/// floor is left exactly as the argmax produced it, and a class at its floor is never raided to
/// satisfy another. Measured effect: the concentric ring structure is gone and the lot histogram
/// follows the pipeline (at 16000² the settled area is the map's proportions inside the
/// pipeline's <i>settlement mask</i>, and the rest of the world is the pipeline's
/// <see cref="MapZone.Wilderness"/> rather than a city's outer ring).
/// </para>
/// </summary>
public sealed class LotZoningPass
{
    /// <summary>Bump when the projection or the floor changes for the same inputs.</summary>
    public int Version => 1;

    /// <summary>
    /// The order the floor is applied in. The classes a building kind needs come first so a tiny
    /// world that cannot afford every floor still serves the placement contract.
    /// </summary>
    private static readonly MapZone[] FloorOrder =
    [
        MapZone.Residential,
        MapZone.Commercial,
        MapZone.Civic,
        MapZone.Education,
        MapZone.Mixed,
        MapZone.Industrial,
        MapZone.Park,
        MapZone.Wilderness
    ];

    /// <summary>
    /// Assigns each lot its <see cref="MapZone"/>: the projection of the pipeline's argmax land
    /// use at the lot's centre, then the class floor. Pure in <c>(landUse, options, lots)</c>;
    /// the only state it touches is the lots' own <see cref="MapLot.Zone"/>.
    /// </summary>
    public void Apply(LandUseModel landUse, MapGenerationOptions options, IReadOnlyList<MapLot> lots)
    {
        ArgumentNullException.ThrowIfNull(landUse);
        ArgumentNullException.ThrowIfNull(options);
        ArgumentNullException.ThrowIfNull(lots);

        if (lots.Count == 0)
            return;

        var zones = new MapZone[lots.Count];
        var counts = new Dictionary<MapZone, int>();
        var settled = 0;

        for (var i = 0; i < lots.Count; i++)
        {
            var (x, y) = Centre(lots[i]);
            var zone = MapZoneProjection.Project(landUse.ClassifyAt(x, y));
            zones[i] = zone;
            counts[zone] = counts.GetValueOrDefault(zone) + 1;
            if (zone != MapZone.Wilderness)
                settled++;
        }

        ApplyFloor(landUse, lots, zones, counts, options, settled);

        for (var i = 0; i < lots.Count; i++)
            lots[i].Zone = zones[i];
    }

    /// <summary>
    /// Tops up every class below its design floor from the settled area. Each class takes the lots
    /// where the pipeline's field for that class is strongest (skipping a lot whose current class
    /// is itself at or below its floor, so a satisfied class is never starved, and never taking
    /// from the surrounding <see cref="MapZone.Wilderness"/>), which is why a floored class lands
    /// where the pipeline says it belongs rather than on a ring.
    /// </summary>
    private static void ApplyFloor(
        LandUseModel landUse,
        IReadOnlyList<MapLot> lots,
        MapZone[] zones,
        Dictionary<MapZone, int> counts,
        MapGenerationOptions options,
        int settled)
    {
        foreach (var target in FloorOrder)
        {
            var floor = Floor(target, options, settled);
            if (counts.GetValueOrDefault(target) >= floor)
                continue;

            foreach (var (index, _) in Rank(landUse, lots, target))
            {
                if (counts.GetValueOrDefault(target) >= floor)
                    break;

                var current = zones[index];
                if (current == target || current == MapZone.Wilderness)
                    continue;
                if (counts.GetValueOrDefault(current) <= Floor(current, options, settled))
                    continue;

                zones[index] = target;
                counts[current]--;
                counts[target] = counts.GetValueOrDefault(target) + 1;
            }
        }
    }

    /// <summary>The class floor: its design share of the settled lots, never fewer than one.</summary>
    private static int Floor(MapZone zone, MapGenerationOptions options, int settled)
    {
        var percent = zone switch
        {
            MapZone.Residential => options.ResidentialPercent,
            MapZone.Commercial => options.CommercialPercent,
            MapZone.Civic => options.CivicPercent,
            MapZone.Education => options.EducationPercent,
            MapZone.Mixed => options.MixedPercent,
            MapZone.Industrial => options.IndustrialPercent,
            MapZone.Park => options.ParkPercent,
            MapZone.Wilderness => options.WildernessPercent,
            _ => 0
        };

        return Math.Max(1, (int)Math.Round(settled * (double)percent / 100.0));
    }

    /// <summary>
    /// The lots ordered by the pipeline's field for <paramref name="target"/>, strongest first;
    /// ties fall to the lowest lot index so the projection stays a pure function of the seed.
    /// </summary>
    private static (int Index, double Score)[] Rank(LandUseModel landUse, IReadOnlyList<MapLot> lots, MapZone target)
    {
        var ranked = new (int Index, double Score)[lots.Count];
        for (var i = 0; i < lots.Count; i++)
        {
            var (x, y) = Centre(lots[i]);
            ranked[i] = (i, MapZoneProjection.ScoreAt(landUse, target, x, y));
        }

        Array.Sort(ranked, static (a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            return byScore != 0 ? byScore : a.Index.CompareTo(b.Index);
        });

        return ranked;
    }

    private static (int X, int Y) Centre(MapLot lot) =>
        ((lot.Bounds.MinX + lot.Bounds.MaxX) / 2, (lot.Bounds.MinY + lot.Bounds.MaxY) / 2);
}
