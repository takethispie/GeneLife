using Genelife.Api.DTOs;
using Genelife.Api.Snapshots;

namespace Genelife.UnitTests.Map;

public class MapFoundationTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Aoi_keeps_the_players_own_genos_outside_the_viewport()
    {
        var snapshot = new WorldSnapshot(
            10,
            2,
            new List<GenosStatus>
            {
                new() { NetworkId = 1, TileX = 0, TileY = 0 },
                new() { NetworkId = 2, TileX = 100, TileY = 100 }
            },
            new List<CompanyStatus>());

        var filtered = AoiFilter.FilterSnapshotByViewport(snapshot, new Viewport(0, 0, 5), alwaysIncludeGenos: 2);

        Assert.Equal(2, filtered.Genoses.Count);
        Assert.Contains(filtered.Genoses, genos => genos.NetworkId == 2);
    }
}
