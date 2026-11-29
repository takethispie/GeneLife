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
        // (MapOptions.Default) is now 32000x32000 (Phase 4), so this test names
        // the size it means instead of inheriting the default.
        var map = new MapGenerator().Generate(
            new MapOptions { Width = 256, Height = 256 },
            MapGenerationOptions.Default);

        Assert.Equal(
            "6AA6A06B8E5D6DD8153B863CA20EC26DBBE626486D965BB50C957835EF97D3DB",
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
            "F9B5A7E8667EF34B8BE362D8E0911AD862AF3F80F6E02B7CF6809FC61621CF1B",
            TileDigest(map));
        Assert.Equal(36, map.Lots.Count);
        Assert.Equal(9, map.SpawnPoints.Count);
    }

    [Fact]
    public void Small_world_with_default_generation_options_is_unchanged()
    {
        var map = new MapGenerator().Generate(new MapOptions { Seed = 42, Width = 64, Height = 64 });

        Assert.Equal(
            "508B252F9E112027E358A74CBC71DBA51ECE13D2B6B7B01BE8F95EE7C7A835AB",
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
            "6C3783DE8F1C5C958E6084897CEC6A994E5B2A211BA86AD37273D169989C4BFD",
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
    /// <b>5</b> when zoning became spatial
    /// (<c>docs/research/road-network-zoning.md</c> §6.1): the terrain is
    /// unchanged, so the tile digests above did NOT move, but the lots' zones and
    /// therefore the spec — which now carries the zone-band options — did.
    /// </summary>
    [Fact]
    public void Signature_is_a_pure_function_of_the_generator_spec()
    {
        var map = new MapGenerator().Generate(
            new MapOptions { Width = 256, Height = 256 },
            MapGenerationOptions.Default);

        Assert.Equal(
            "52421F95E1A1426411564998F4C87C8D9840341317452B19E271A99855743011",
            map.CanonicalSignature);
    }

    /// <summary>
    /// The correctness gate for the 32000×32000 ruling: generation must be a
    /// pure function of the coordinate, so a world far larger than any dense
    /// array could hold is classified on demand. <c>RoadSpacing = 32000</c> keeps
    /// the lot list tiny on purpose — the point under test is that terrain no
    /// longer scales with area, not the lot pitch.
    /// </summary>
    [Fact]
    public void Generation_is_a_pure_function_at_32000x32000()
    {
        var map = new MapGenerator().Generate(
            new MapOptions { Width = 32000, Height = 32000 },
            new MapGenerationOptions { RoadSpacing = 32000, WaterFraction = 0f });

        Assert.Equal(32000 * 32000, map.Tiles.Count);
        Assert.Equal(TileFlags.Land | TileFlags.Road, map.FlagsAt(new TileCoord(0, 0)));
        Assert.Equal(TileFlags.Land, map.FlagsAt(new TileCoord(1, 1)));
        Assert.Equal(TileFlags.None, map.FlagsAt(new TileCoord(32000, 0)));
    }
}
