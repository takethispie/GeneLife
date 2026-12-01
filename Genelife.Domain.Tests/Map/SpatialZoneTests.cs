using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Lots;
using Genelife.Map.Generation.Zoning;

namespace Genelife.UnitTests.Map;

/// <summary>
/// The P6 lot-zoning contract
/// (<c>docs/research/world-generation/04-minecraft-style-pipeline/README.md</c> §4): a lot's
/// <see cref="MapZone"/> is the <b>projection of the world-generation pipeline's argmax land
/// use</b> plus a class floor — where the settlement graph put the lot, not how far it is from
/// the world centre. The concentric centre-distance ring rule these tests used to pin is gone;
/// what they pin now is that the projection is faithful, deterministic, and still keeps the map
/// buildable.
/// </summary>
public class SpatialZoneTests
{
    private static LandUseModel LandUse(MapOptions options)
    {
        var terrainOptions = MapGenerator.ResolveTerrainOptions(options);
        return PassContext.ForProductWorld(options, MapGenerationOptions.Default, terrainOptions).LandUse!;
    }

    private static (int X, int Y) Centre(MapLot lot) =>
        ((lot.Bounds.MinX + lot.Bounds.MaxX) / 2, (lot.Bounds.MinY + lot.Bounds.MaxY) / 2);

    [Fact]
    public void All_eight_zone_classes_are_representable()
    {
        var map = new MapGenerator().Generate(new MapOptions { Seed = 1, Width = 4096, Height = 4096 });

        var present = map.Lots.Select(l => l.Zone).Distinct().ToHashSet();

        foreach (var zone in Enum.GetValues<MapZone>())
            Assert.Contains(zone, present);
    }

    [Fact]
    public void Zone_assignment_is_deterministic_for_the_same_seed()
    {
        var generator = new MapGenerator();
        var options = new MapOptions { Seed = 3, Width = 512, Height = 512 };

        var first = generator.Generate(options).Lots.Select(l => l.Zone);
        var second = generator.Generate(options).Lots.Select(l => l.Zone);

        Assert.Equal(first, second);
    }

    [Fact]
    public void Zone_is_spatial_not_a_lot_index_quota()
    {
        // The old rule was a contiguous quota over the lot index, so the first N lots shared a
        // single zone. The projection reads the pipeline's fields, which cross, so a run of the
        // list spans several zones.
        var map = new MapGenerator().Generate(new MapOptions { Seed = 5, Width = 1024, Height = 1024 });

        var distinctInFirstHundred = map.Lots.Take(100).Select(l => l.Zone).Distinct().Count();

        Assert.True(distinctInFirstHundred >= 3,
            $"expected the first 100 lots to span several zones, saw {distinctInFirstHundred}");
    }

    [Fact]
    public void The_floor_never_invents_or_removes_countryside()
    {
        // The class floor re-scores settled lots against the map's design proportions; it never
        // takes a lot from the pipeline's rural fabric (and never makes one). A lot the pipeline's
        // argmax calls rural therefore stays Wilderness, which is what keeps "the countryside the
        // PO objected to losing" a property of the projection and not of the floor.
        var options = new MapOptions { Seed = 7, Width = 4096, Height = 4096 };
        var map = new MapGenerator().Generate(options);
        var landUse = LandUse(options);

        var checkedAny = false;
        foreach (var lot in map.Lots)
        {
            var (x, y) = Centre(lot);
            if (MapZoneProjection.Project(landUse.ClassifyAt(x, y)) != MapZone.Wilderness)
                continue;

            checkedAny = true;
            Assert.Equal(MapZone.Wilderness, lot.Zone);
        }

        Assert.True(checkedAny, "no rural lots to check");
    }

    [Fact]
    public void Offices_schools_and_shelters_can_be_placed_on_a_generated_world()
    {
        // The card's acceptance. A building of kind K may only stand on a K or Mixed lot
        // (WorldMap.CanPlace), so this is the test that fails when the projection starves the
        // consumers of Commercial / Education / Civic / Mixed:
        //   office  -> Commercial (or Mixed)
        //   school  -> Education  (or Mixed)
        //   shelter -> Civic      (or Mixed) — a shelter is a Civic building
        var map = new MapGenerator().Generate(new MapOptions { Seed = 31, Width = 512, Height = 512 });
        var worldMap = new WorldMap();
        worldMap.Load(map, 1);

        var kinds = new (string Name, BuildingKind Kind, Footprint Footprint)[]
        {
            ("office", BuildingKind.Office, BuildingFootprints.ForOffice(12)),
            ("school", BuildingKind.School, BuildingFootprints.ForSchool(40)),
            ("shelter", BuildingKind.Civic, BuildingFootprints.ForProperty(6, isShelter: true))
        };

        foreach (var (name, kind, footprint) in kinds)
        {
            var result = worldMap.TryChooseAnchor(kind, footprint, "test", out _, out var lot, out var message);

            Assert.True(result == PlacementError.None, $"could not place a {name}: {result} {message}");
            Assert.NotNull(lot);
            Assert.True(
                lot!.Zone == WorldMap.ZoneFor(kind) || lot.Zone == MapZone.Mixed,
                $"a {name} was offered a {lot.Zone} lot");
        }
    }

    [Fact]
    public void Moving_to_spatial_zones_changes_the_signature()
    {
        // The spec string carries the zone-floor options and GeneratorVersion is 13 (5 when zoning
        // went spatial, 6 when the road network became tiered, 7 when production cut over to the
        // world-generation pass pipeline, 8 when P6 projected the pipeline's argmax onto the lots,
        // 9 when the road network was first rebuilt as a hierarchy instead of a jittered lattice,
        // 10 when that hierarchy was rebuilt as the §12 road tree, 11 when the district grid stopped
        // being one world-spanning lattice and became a varied frame plus per-cell neighbourhood
        // plans, 12 when the corridor frame gained the arterial tier at the target's 768 m interval,
        // 13 when land use moved to a 32-tile lattice with a per-tile natural cover),
        // so a world generated under an older rule can never share a signature with one
        // generated under the current rule (clients purge on it).
        Assert.Equal(13, MapGenerator.GeneratorVersion);
        // went spatial, 6 when the road network became tiered, 7 when production cut over to the
        // world-generation pass pipeline, 8 when P6 projected the pipeline's argmax onto the lots,
        // 9 when the road network was first rebuilt as a hierarchy instead of a jittered lattice,
        // 10 when that hierarchy was rebuilt as the §12 road tree, 11 when the district grid stopped
        // being one world-spanning lattice and became a varied frame plus per-cell neighbourhood
<<<<<<< HEAD
        // plans, 12 when the corridor frame gained the arterial tier at the target's 768 m interval,
        // 13 when land use moved to a 32-tile lattice with a per-tile natural cover),
        // so a world generated under an older rule can never share a signature with one
        // generated under the current rule (clients purge on it).
        Assert.Equal(13, MapGenerator.GeneratorVersion);
=======
        // plans, 12 when land use moved to a 32-tile lattice with a per-tile natural cover), so a
        // world generated under an older rule can never share a signature with one generated under
        // the current rule (clients purge on it).
        Assert.Equal(12, MapGenerator.GeneratorVersion);
>>>>>>> e690619 (fix(roads): keep the collector frame and the fabric continuous on a finer zoning lattice)

        var signature = new MapGenerator()
            .Generate(new MapOptions { Width = 256, Height = 256 }, MapGenerationOptions.Default)
            .CanonicalSignature;

        Assert.NotEqual("80B6D2E6A5351D85D7242E8C4919741598851215740C1ED123CE3AC2DF8FB59C", signature);
    }

    [Fact]
    public void Zone_rule_reads_only_the_spec_inputs()
    {
        // Same spec inputs ⇒ same zones even from independent generators/processes
        // (pure function, Rule 1 / §3) — the cross-client agreement the manifest's
        // SpecHash relies on.
        var a = new MapGenerator().Generate(new MapOptions { Seed = 11, Width = 768, Height = 768 });
        var b = new MapGenerator().Generate(new MapOptions { Seed = 11, Width = 768, Height = 768 });

        Assert.Equal(a.Lots.Select(l => (l.Id, l.Zone)), b.Lots.Select(l => (l.Id, l.Zone)));
        Assert.Equal(a.CanonicalSignature, b.CanonicalSignature);
    }
}
