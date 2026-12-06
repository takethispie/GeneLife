using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Lots;
using Genelife.Map.Generation.Zoning;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Pins the pipeline-land-use → map-zone table of
/// <see cref="MapZoneProjection"/> (P6 "lots and zoning", world-generation pass 7 → the lot
/// layer). The two vocabularies are deliberately different shapes, so the mapping is a contract:
/// a building kind is placed against <see cref="MapZone"/> (see <see cref="WorldMap.ZoneFor"/>),
/// never against the pipeline's land-use class.
/// </summary>
public class MapZoneProjectionTests
{
    [Theory(Timeout = TestTimeouts.FastLoop)]
    // Rural matrix -> the unbuilt nature.
    [InlineData(Zone.Nature, MapZone.Wilderness)]
    [InlineData(Zone.Scrub, MapZone.Wilderness)]
    [InlineData(Zone.Pasture, MapZone.Wilderness)]
    [InlineData(Zone.Arable, MapZone.Wilderness)]
    [InlineData(Zone.Orchard, MapZone.Wilderness)]
    [InlineData(Zone.Forest, MapZone.Wilderness)]
    // The mixed-use rule: the pipeline's hamlet is the map's universal buildable fallback.
    [InlineData(Zone.Hamlet, MapZone.Mixed)]
    // Residential densities.
    [InlineData(Zone.ResidentialLow, MapZone.Residential)]
    [InlineData(Zone.ResidentialMid, MapZone.Residential)]
    [InlineData(Zone.ResidentialHigh, MapZone.Residential)]
    // The downtown core is where the offices go.
    [InlineData(Zone.Core, MapZone.Commercial)]
    [InlineData(Zone.Civic, MapZone.Civic)]
    [InlineData(Zone.Park, MapZone.Park)]
    // Industry, the port and the quarry.
    [InlineData(Zone.IndustryLight, MapZone.Industrial)]
    [InlineData(Zone.IndustryHeavy, MapZone.Industrial)]
    [InlineData(Zone.Port, MapZone.Industrial)]
    [InlineData(Zone.Quarry, MapZone.Industrial)]
    public void Every_land_use_class_projects_onto_a_map_zone(Zone zone, MapZone expected) =>
        Assert.Equal(expected, MapZoneProjection.Project(zone));

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Every_land_use_class_is_covered()
    {
        foreach (var zone in Enum.GetValues<Zone>())
        {
            // Throws (or drifts to Wilderness) for an unmapped class; assert the mapping is total.
            var projected = MapZoneProjection.Project(zone);
            Assert.True(Enum.IsDefined(projected), $"{zone} projected to an undefined MapZone");
        }
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Every_map_zone_that_the_placement_contract_needs_has_a_score_source()
    {
        // The floor ranks lots by MapZoneProjection.ScoreAt(zone). Every zone a building kind can
        // require (WorldMap.ZoneFor) plus the classes the tests assert must score without throwing.
        var options = new MapOptions { Seed = 1, Width = 512, Height = 512 };
        var landUse = PassContext.ForProductWorld(options).LandUse!;

        foreach (var zone in Enum.GetValues<MapZone>())
        {
            var score = MapZoneProjection.ScoreAt(landUse, zone, 0, 0);
            Assert.False(double.IsNaN(score), $"{zone} produced a NaN score");
        }
    }
}
