using Genelife.Map.Generation.Zoning;

namespace Genelife.Map.Generation.Lots;

/// <summary>
/// The P6 projection: the pipeline's land-use vocabulary
/// (<see cref="Zone"/>, the argmax of the independent per-class fields) mapped onto the
/// lot layer's consumer vocabulary (<see cref="MapZone"/>, the class a building kind is
/// placed against — see <see cref="WorldMap.ZoneFor"/>).
///
/// <para>
/// The two vocabularies are deliberately not the same shape. The pipeline's 17 classes are a
/// <i>land-use</i> taxonomy (three residential densities, a downtown core, light and heavy
/// industry, a port, a quarry, six rural classes); the map's 8 classes are a <i>placement</i>
/// taxonomy (one per building kind plus the wildcard). This table is the whole of the bridge:
/// </para>
///
/// <list type="table">
/// <item><description>rural (Nature, Scrub, Pasture, Arable, Orchard, Forest) → <see cref="MapZone.Wilderness"/></description></item>
/// <item><description>Hamlet → <see cref="MapZone.Mixed"/> (the mixed-use rule below)</description></item>
/// <item><description>ResidentialLow/Mid/High → <see cref="MapZone.Residential"/></description></item>
/// <item><description>Core → <see cref="MapZone.Commercial"/> (the downtown works — offices and shops)</description></item>
/// <item><description>Civic → <see cref="MapZone.Civic"/></description></item>
/// <item><description>Park → <see cref="MapZone.Park"/></description></item>
/// <item><description>IndustryLight/Heavy, Port, Quarry → <see cref="MapZone.Industrial"/></description></item>
/// </list>
///
/// <para>
/// <b>The new Mixed rule.</b> The pipeline has no "mixed" class: its land use is per-class and
/// exclusive. Its <see cref="Zone.Hamlet"/> — the smallest settlement, the class that exists only
/// where a handful of buildings cluster on a road — is the pipeline's mixed-use fabric, so it is
/// the projection's source for <see cref="MapZone.Mixed"/>, the universal buildable fallback.
/// </para>
/// </summary>
public static class MapZoneProjection
{
    /// <summary>The map class a pipeline land-use class projects onto (the table above).</summary>
    public static MapZone Project(Zone zone) => zone switch
    {
        Zone.Nature or Zone.Scrub or Zone.Pasture or Zone.Arable or Zone.Orchard or Zone.Forest
            => MapZone.Wilderness,

        Zone.Hamlet => MapZone.Mixed,

        Zone.ResidentialLow or Zone.ResidentialMid or Zone.ResidentialHigh
            => MapZone.Residential,

        Zone.Core => MapZone.Commercial,
        Zone.Civic => MapZone.Civic,
        Zone.Park => MapZone.Park,

        Zone.IndustryLight or Zone.IndustryHeavy or Zone.Port or Zone.Quarry
            => MapZone.Industrial,

        _ => MapZone.Wilderness
    };

    /// <summary>
    /// The score a map class draws from the pipeline's fields at a tile — the best of the fields
    /// that feed it, so a class is as strong as its strongest source. This is what the class floor
    /// (<see cref="LotZoningPass"/>) ranks by, which is why a floored class still appears where the
    /// pipeline's own field says it belongs.
    /// </summary>
    public static double ScoreAt(LandUseModel landUse, MapZone zone, int tileX, int tileY) => zone switch
    {
        MapZone.Commercial => landUse.ClassScoreAt(Zone.Core, tileX, tileY),
        MapZone.Civic => landUse.ClassScoreAt(Zone.Civic, tileX, tileY),
        // The pipeline's public-institution class is one field; the map splits it into the town
        // hall (Civic) and the school (Education), so both rank by the same source.
        MapZone.Education => landUse.ClassScoreAt(Zone.Civic, tileX, tileY),
        MapZone.Mixed => landUse.ClassScoreAt(Zone.Hamlet, tileX, tileY),
        MapZone.Residential => Math.Max(
            landUse.ClassScoreAt(Zone.ResidentialLow, tileX, tileY),
            Math.Max(
                landUse.ClassScoreAt(Zone.ResidentialMid, tileX, tileY),
                landUse.ClassScoreAt(Zone.ResidentialHigh, tileX, tileY))),
        MapZone.Industrial => Math.Max(
            Math.Max(
                landUse.ClassScoreAt(Zone.IndustryLight, tileX, tileY),
                landUse.ClassScoreAt(Zone.IndustryHeavy, tileX, tileY)),
            Math.Max(
                landUse.ClassScoreAt(Zone.Port, tileX, tileY),
                landUse.ClassScoreAt(Zone.Quarry, tileX, tileY))),
        MapZone.Park => landUse.ClassScoreAt(Zone.Park, tileX, tileY),
        MapZone.Wilderness => landUse.ClassScoreAt(Zone.Nature, tileX, tileY),
        _ => 0
    };
}
