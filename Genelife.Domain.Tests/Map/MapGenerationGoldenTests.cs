using System.Security.Cryptography;
using Genelife.Map;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Pins the generated world bit-for-bit. The generator changed *how* the world
/// is produced — a coordinate is now classified on demand instead of written
/// into a dense array (<c>docs/research/world-scale-migration-32000.md</c> §5.2)
/// — while the phase-1 rewrite itself was behaviour-preserving.
///
/// <para>
/// These digests were then re-pinned deliberately, by the building-sizing
/// migration (<c>docs/research/building-sizing-and-world-scale.md</c>): the
/// default <see cref="MapGenerationOptions.RoadSpacing"/> rose from 12 to 24 so a
/// lot can contain a properly-sized footprint, and water is no longer placed
/// inside a lot interior (a dry parcel). Both change the world on purpose, so
/// <see cref="MapGenerator.GeneratorVersion"/> was bumped to 3 in the same change
/// and the pins below followed it.
/// </para>
///
/// <para>
/// They were re-pinned a second time when water stopped being a global sequential
/// rejection sample and became a per-coordinate predicate
/// (<see cref="MapGenerator"/>'s <c>WaterField</c>): the water fill was the last
/// <c>O(world area)</c> structure in the generator and made a 32000² world take
/// tens of minutes. <b>The scattered water tiles therefore moved, on purpose and
/// unavoidably</b> — a global sequential sample has no closed form, so no
/// <c>O(1)</c> predicate can reproduce it bit-for-bit. The character of the world
/// is unchanged (scattered water, dry centre, dry lot interiors) and the
/// water-free <see cref="Water_free_world_is_unchanged"/> digest below did not
/// move at all, which is the evidence that only the water draw changed.
/// <see cref="MapGenerator.GeneratorVersion"/> went to 4 in the same change.
/// </para>
///
/// <para>
/// The tile digests did <b>not</b> move when zoning went spatial
/// (<c>docs/research/road-network-zoning.md</c> §6.1, <see cref="MapGenerator"/>
/// version 5): the terrain classifier is untouched. Only the lots' zones — and so
/// the spec signature below — changed.
/// </para>
///
/// <para>
/// They were re-pinned a third time by the tiered road network
/// (<c>docs/research/road-network-zoning.md</c> §6.2-6.4, <see cref="MapGenerator"/>
/// version 6): roads are no longer one uniform lattice — the core gains arterials
/// and ring collectors, the industrial band gets a coarser lattice, and nature
/// gets routed lanes only — so the terrain moves <b>on purpose</b> and the digests
/// below follow it. The residential band keeps the historic <c>RoadSpacing</c>
/// lattice exactly, which is asserted separately by
/// <c>TieredRoadNetworkTests.Residential_band_keeps_the_historic_lattice</c>.
/// </para>
/// </summary>
public class MapGenerationGoldenTests
{
    /// <summary>Row-major SHA-256 over the tile flags — the world's output, independent of how it is stored.</summary>
    private static string TileDigest(GeneratedMap map)
    {
        var bounds = map.Options.Bounds;
        var bytes = new byte[bounds.Area];
        var index = 0;
        for (var y = bounds.MinY; y <= bounds.MaxY; y++)
        for (var x = bounds.MinX; x <= bounds.MaxX; x++)
            bytes[index++] = (byte)map.FlagsAt(new TileCoord(x, y));

        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    [Fact]
    public void TwoFiftySix_world_is_unchanged()
    {
        // Pins the historical 256x256 world explicitly: the product default
        // (MapOptions.Default) is no longer 256, so this test names the size it
        // means instead of inheriting the default.
        var map = new MapGenerator().Generate(
            new MapOptions { Width = 256, Height = 256 },
            MapGenerationOptions.Default);

        Assert.Equal(
            "48EBA3C6E233BD9DB4399018EC82AC2C2BCD914B83ACD98828F08D85310DFDF0",
            TileDigest(map));
        Assert.Equal(100, map.Lots.Count);
        Assert.Equal(9, map.SpawnPoints.Count);
    }

    [Fact]
    public void Small_world_with_custom_generation_options_is_unchanged()
    {
        var map = new MapGenerator().Generate(
            new MapOptions { Seed = 7, Width = 64, Height = 64 },
            new MapGenerationOptions { RoadSpacing = 10, WaterFraction = 0.01f });

        Assert.Equal(
            "0C280B38F3638C81B6588EB7F0F6D8FC9A3B8B4D413EE09B8EE9CC13C6705DE1",
            TileDigest(map));
        Assert.Equal(36, map.Lots.Count);
        Assert.Equal(9, map.SpawnPoints.Count);
    }

    [Fact]
    public void Small_world_with_default_generation_options_is_unchanged()
    {
        var map = new MapGenerator().Generate(new MapOptions { Seed = 42, Width = 64, Height = 64 });

        Assert.Equal(
            "2B38CDFC7BA52704819554067828B11F66902095AE03F97BBD066D8A0C173ADA",
            TileDigest(map));
        Assert.Equal(4, map.Lots.Count);
    }

    [Fact]
    public void Water_free_world_is_unchanged()
    {
        var map = new MapGenerator().Generate(
            new MapOptions { Seed = 3, Width = 32, Height = 32 },
            new MapGenerationOptions { WaterFraction = 0f, RoadSpacing = 8 });

        Assert.Equal(
            "F6DF1780B97A0235A0CA0D80B809E6F5E77D85E7A370E7CB189A89D63A68C25E",
            TileDigest(map));
        Assert.Equal(9, map.Lots.Count);
    }

    /// <summary>
    /// The signature is a hash of the generator SPEC, not of the tiles — that is
    /// what makes it a few dozen bytes instead of gigabytes. Pinning the value is
    /// deliberate: <see cref="MapGenerator.GeneratorVersion"/> is part of the
    /// spec, so a change to the algorithm or the spec format is meant to move
    /// this constant (and its version) on purpose, never silently reuse a
    /// signature that would then describe two different worlds. It moved to
    /// <b>6</b> when the road network became tiered
    /// (<c>docs/research/road-network-zoning.md</c> §6.2-6.4): the spec now
    /// carries the region radii, the industrial pitch and the lane options.
    /// </summary>
    [Fact]
    public void Signature_is_a_pure_function_of_the_generator_spec()
    {
        var map = new MapGenerator().Generate(
            new MapOptions { Width = 256, Height = 256 },
            MapGenerationOptions.Default);

        Assert.Equal(
            "1B0A2C39792AFAB6BBD67F29EF8FAA287884F75CC60B5998499F9F5C46F54B08",
            map.CanonicalSignature);
    }

    /// <summary>
    /// The correctness gate for the product world extent: generation must be a
    /// pure function of the coordinate, so a world far larger than any dense
    /// array could hold is classified on demand. <c>RoadSpacing</c> is set to the
    /// world's own width so the lot list stays tiny on purpose — the point under
    /// test is that terrain no longer scales with area, not the lot pitch.
    /// </summary>
    [Fact]
    public void Generation_is_a_pure_function_at_the_product_extent()
    {
        var map = new MapGenerator().Generate(
            new MapOptions { Width = MapOptions.Default.Width, Height = MapOptions.Default.Height },
            new MapGenerationOptions { RoadSpacing = MapOptions.Default.Width, WaterFraction = 0f });

        Assert.Equal((long)MapOptions.Default.Width * MapOptions.Default.Height, map.Tiles.Count);
        Assert.Equal(TileFlags.Land | TileFlags.Road, map.FlagsAt(new TileCoord(0, 0)));
        Assert.Equal(TileFlags.Land, map.FlagsAt(new TileCoord(1000, 500)));
        Assert.Equal(TileFlags.None, map.FlagsAt(new TileCoord(MapOptions.Default.Width, 0)));
    }
}
