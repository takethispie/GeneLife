using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// The zoning change of <c>docs/research/road-network-zoning.md</c> §6.1: a lot's
/// <see cref="MapZone"/> is now a pure, spatial function of the lot's centre —
/// centre-distance rings jittered by the coarse hash — instead of a quota over the
/// lot index. These tests pin the properties the road-network card depends on:
/// every class is expressible, the assignment is deterministic, and it is genuinely
/// spatial (commerce/civic cluster in the core, wilderness/industrial at the edge).
/// </summary>
public class SpatialZoneTests
{
    private static double CentreDistance(MapLot lot, MapBounds bounds)
    {
        // Mirror MapGenerator.AssignZones exactly: integer lot centre, half-extent,
        // and the origin-centred half-tile offset, so a lot on a band edge lands on
        // the same side here as in the generator.
        var centreX = (bounds.MinX + bounds.MaxX) / 2.0;
        var centreY = (bounds.MinY + bounds.MaxY) / 2.0;
        var cx = (lot.Bounds.MinX + lot.Bounds.MaxX) / 2;
        var cy = (lot.Bounds.MinY + lot.Bounds.MaxY) / 2;
        var nx = (cx - centreX) / (bounds.Width / 2.0);
        var ny = (cy - centreY) / (bounds.Height / 2.0);
        return Math.Sqrt(nx * nx + ny * ny);
    }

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
        // The old rule was a contiguous quota over the lot index, so the first N
        // lots shared a single zone. A spatial rule scatters several zones across
        // any sufficiently large run of the list.
        var map = new MapGenerator().Generate(new MapOptions { Seed = 5, Width = 1024, Height = 1024 });

        var distinctInFirstHundred = map.Lots.Take(100).Select(l => l.Zone).Distinct().Count();

        Assert.True(distinctInFirstHundred >= 3,
            $"expected the first 100 lots to span several zones, saw {distinctInFirstHundred}");
    }

    [Fact]
    public void Distance_decides_the_ring_not_the_lot_index()
    {
        // The ring order runs Commerce/Civic/Education -> ... -> Industrial/Wilderness
        // from the centre out, so the mean centre-distance of the downtown classes must
        // be clearly smaller than that of the edge classes.
        var map = new MapGenerator().Generate(new MapOptions { Seed = 2, Width = 4096, Height = 4096 });
        var bounds = map.Options.Bounds;

        double MeanDistance(params MapZone[] zones)
        {
            var lots = map.Lots.Where(l => zones.Contains(l.Zone)).ToList();
            Assert.NotEmpty(lots);
            return lots.Average(l => CentreDistance(l, bounds));
        }

        var downtown = MeanDistance(MapZone.Commercial, MapZone.Civic, MapZone.Education);
        var middle = MeanDistance(MapZone.Residential);
        var edge = MeanDistance(MapZone.Industrial, MapZone.Wilderness);

        Assert.True(downtown < middle, $"downtown {downtown:F3} should be nearer the centre than residential {middle:F3}");
        Assert.True(middle < edge, $"residential {middle:F3} should be nearer the centre than the edge classes {edge:F3}");

        // The core is never nature: no lot within the historic core radius is zoned
        // Wilderness.
        Assert.DoesNotContain(map.Lots.Where(l => CentreDistance(l, bounds) < 0.15),
            l => l.Zone == MapZone.Wilderness);
    }

    [Fact]
    public void Moving_to_spatial_zones_changes_the_signature()
    {
        // The spec string now carries the zone-band options and GeneratorVersion is
        // 7 (5 when zoning went spatial, 6 when the road network became tiered, 7 when
        // production cut over to the world-generation pass pipeline), so a world
        // generated under an older rule can never share a signature with one generated
        // under the current rule (clients purge on it).
        Assert.Equal(7, MapGenerator.GeneratorVersion);

        var signature = new MapGenerator()
            .Generate(new MapOptions { Width = 256, Height = 256 }, MapGenerationOptions.Default)
            .CanonicalSignature;

        Assert.NotEqual("1E01F9C486DB58E5AEA992EFDDF7A70AE0FDDA65D92D6AFFC7AD72A4BEC43FE8", signature);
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
