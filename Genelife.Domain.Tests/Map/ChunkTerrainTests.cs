using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// The overview class boundaries: empty country is <c>Wild</c>, the coarse industrial
/// lattice is <c>Sparse</c>, the dense residential lattice is <c>Settled</c>, and the
/// core's arterials/rings (which push a chunk past the dense grid's own footprint) are
/// <c>Dense</c>.
///
/// <para>
/// This is a pure function of the built-tile count and the rect's area, so it needs no
/// world to assert. The tests that compared <see cref="ChunkTerrain.Dominant"/> and
/// <see cref="ChunkTerrain.BuiltTiles"/> against a scanned generated world went with the
/// map-generating coverage.
/// </para>
/// </summary>
public class ChunkTerrainTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Classify_separates_empty_country_from_settlement()
    {
        Assert.Equal("None", ChunkTerrain.Classify(0, 0));
        Assert.Equal("Wild", ChunkTerrain.Classify(0, 4096));
        Assert.Equal("Sparse", ChunkTerrain.Classify(160, 4096));   // 3.9%
        Assert.Equal("Settled", ChunkTerrain.Classify(300, 4096));  // 7.3%
        Assert.Equal("Dense", ChunkTerrain.Classify(500, 4096));    // 12.2%
    }
}
