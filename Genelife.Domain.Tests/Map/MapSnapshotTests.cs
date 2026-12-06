using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

public class MapSnapshotTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void BuildMapSnapshot_run_length_encoding_covers_every_tile_exactly()
    {
        using var engine = new SimulationEngine();
        engine.Initialize();

        var snapshot = engine.BuildMapSnapshot();
        var map = engine.MapContext!.Map;
        var layout = map.Layout!;

        Assert.Equal("world", snapshot.MapId);
        Assert.Equal(snapshot.Width * snapshot.Height, snapshot.Tiles.Sum(run => run.Length));

        var flags = new Dictionary<(int X, int Y), string>();
        foreach (var run in snapshot.Tiles)
        {
            Assert.InRange(run.Length, 1, snapshot.Width);
            for (var offset = 0; offset < run.Length; offset++)
                flags[(run.X + offset, run.Y)] = run.Flags;
        }

        for (var y = snapshot.MinY; y <= snapshot.MaxY; y++)
        {
            for (var x = snapshot.MinX; x <= snapshot.MaxX; x++)
            {
                Assert.True(flags.TryGetValue((x, y), out var actual), $"Missing tile {x},{y}");
                Assert.Equal(layout.FlagsAt(new TileCoord(x, y)).ToString(), actual);
            }
        }

        Assert.Equal(map.Placements.Count, snapshot.Buildings.Count);
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(256, 256, true)]
    [InlineData(512, 512, true)]
    [InlineData(512, 513, false)]
    [InlineData(16000, 16000, false)]
    [InlineData(0, 0, true)]
    public void Whole_map_snapshot_support_follows_the_tile_budget(int width, int height, bool expected) =>
        Assert.Equal(expected, MapChunkProtocol.WholeMapSnapshotSupported(width, height));

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void BuildMapSnapshot_omits_tiles_above_the_whole_map_tile_budget()
    {
        // 1024×1024 = 1,048,576 tiles > the 262,144-tile budget. Generation is a
        // pure function of the coordinate, so this is cheap to stand up.
        using var engine = new SimulationEngine();
        engine.MapOptions = new MapOptions { Width = 1024, Height = 1024 };
        engine.Initialize();

        Assert.False(engine.IsWholeMapSnapshotSupported());

        var snapshot = engine.BuildMapSnapshot();

        // No O(area) materialisation: the world is served by the chunk protocol.
        Assert.Empty(snapshot.Tiles);
        // Metadata is still served, so Welcome/MapStatus keep working.
        Assert.Equal("world", snapshot.MapId);
        Assert.Equal(1024, snapshot.Width);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void BuildMapSnapshot_materialises_tiles_within_the_tile_budget()
    {
        using var engine = new SimulationEngine();
        engine.MapOptions = new MapOptions { Width = 256, Height = 256 };
        engine.Initialize();

        Assert.True(engine.IsWholeMapSnapshotSupported());

        var snapshot = engine.BuildMapSnapshot();
        Assert.Equal(256 * 256, snapshot.Tiles.Sum(run => run.Length));
    }
}
