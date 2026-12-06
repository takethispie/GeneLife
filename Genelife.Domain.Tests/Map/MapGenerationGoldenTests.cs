using System.Security.Cryptography;
using Genelife.Map;
using Genelife.Map.Generation;

namespace Genelife.UnitTests.Map;

/// <summary>
/// Pins the generated world bit-for-bit. The generator changed *how* the world
/// is produced — a coordinate is now classified on demand instead of written
/// into a dense array — while the phase-1 rewrite itself was behaviour-preserving.
///
/// <para>
/// These digests were then re-pinned deliberately, by the building-sizing
/// migration (<c>docs/archive/building-sizing-and-world-scale.md</c>): the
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
/// <c>O(world area)</c> structure in the generator and made a world-scale map take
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
/// (<c>docs/archive/road-network-zoning.md</c> §6.1, <see cref="MapGenerator"/>
/// version 5): the terrain classifier is untouched. Only the lots' zones — and so
/// the spec signature below — changed.
/// </para>
///
/// <para>
/// They were re-pinned a third time by the tiered road network
/// (<c>docs/archive/road-network-zoning.md</c> §6.2-6.4, <see cref="MapGenerator"/>
/// version 6): roads are no longer one uniform lattice — the core gains arterials
/// and ring collectors, the industrial band gets a coarser lattice, and nature
/// gets routed lanes only — so the terrain moves <b>on purpose</b> and the digests
/// below follow it. The residential band keeps the historic <c>RoadSpacing</c>
/// lattice exactly, which is asserted separately by
/// <c>TieredRoadNetworkTests.Residential_band_keeps_the_historic_lattice</c>.
/// </para>
///
/// <para>
/// They were re-pinned a fourth time by the production cut-over to the world-generation
/// pass pipeline (<see cref="MapGenerator"/> version 7): the terrain, the argmax land use
/// and the road network now come from the pipeline instead of the pinned classifier. The
/// old values are recorded in the card handoff so the change is reviewable rather than
/// asserted. The lot layer still comes from the historic <c>BuildLots</c>/<c>AssignZones</c>
/// path because P6 (lots and zoning) is unimplemented.
/// </para>
///
/// <para>
/// They were re-pinned back to their <b>pre-#209</b> values by <c>t_122f4227</c> (still
/// <see cref="MapGenerator"/> version 7). The pipeline's road network is settlement-confined
/// and 16 km-calibrated, so below the product extent it cannot give the legacy lot layer
/// (kept until P6) frontage on the lot lattice — a lot is buildable only when one of its
/// edges is a road, and 128² seed 31 has no road tiles at all. Below the product extent the
/// historical classifier is therefore the world, byte-for-byte the world before the
/// cut-over, and every digest below is the one this file pinned before #209. The production
/// cut-over to dense generation at creation (#339) left those digests untouched. The product
/// extent is pinned differently —
/// <see cref="Product_world_is_generated_as_one_dense_plane"/> asserts the plane's shape and the
/// number of pipeline executions, not a tile digest, so there is no product-extent digest to go
/// looking for.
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

    [Fact(Timeout = TestTimeouts.FastLoop)]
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

    [Fact(Timeout = TestTimeouts.FastLoop)]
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

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Small_world_with_default_generation_options_is_unchanged()
    {
        var map = new MapGenerator().Generate(new MapOptions { Seed = 42, Width = 64, Height = 64 });

        Assert.Equal(
            "2B38CDFC7BA52704819554067828B11F66902095AE03F97BBD066D8A0C173ADA",
            TileDigest(map));
        Assert.Equal(4, map.Lots.Count);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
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
    /// (<c>docs/archive/road-network-zoning.md</c> §6.2-6.4): the spec now
    /// carries the region radii, the industrial pitch and the lane options.
    /// <para>
    /// It moved again for version <b>8</b> (P6, the lot-zoning projection): the
    /// version is part of the spec, and the lots' <see cref="MapZone"/> is part of
    /// the world even though the tile digests above are untouched by it — the same
    /// relationship version 5 had to version 4.
    /// </para>
    ///
    /// <para>
    /// It moved to <b>9</b> for the road-hierarchy rewrite (<c>t_6991390f</c>): the
    /// three interleaved lattices are replaced by trunk routes plus confined district
    /// streets, so the pipeline world's tiles move and the version — which is part of
    /// the spec — moves with them. The old value was
    /// <c>468BE72C2696699A51A84EB4F908CB6D326306BE5F74C5BD7491A6CE77476324</c> (version 8).
    /// The legacy tile digests above did not move: below the product extent the
    /// historical classifier is still the world.
    /// </para>
    ///
    /// <para>
    /// It moved again to <b>10</b> for the §12 road-tree rewrite (<c>t_b6593e57</c>): the
    /// version 9 hierarchy was a first attempt (<c>#215</c>), and this rebuild — highways as a
    /// settlement minimum-spanning tree plus extra long non-crossing branches, boulevards a
    /// landmark tree, arterials short connectors to the nearest trunk node, and collectors/locals
    /// confined to the settled fabric — is a second, distinct world rule. Two different road rules
    /// must never share a signature, so the version (which is part of the spec) moves with them.
    /// The <b>previous signature — v9</b> was
    /// <c>6350A45B2E45DEBCE2B0A688F0D126F986D8483B59EF05AC7C7FA2265D9E3041</c>. The legacy tile
    /// digests above did not move: the road change is a pipeline-extent change, and below the
    /// product extent the historical classifier is still the world.
    /// </para>
    /// <para>
    /// It moved again to <b>11</b> for the end of the world-spanning district lattice (<c>t_6991390f</c>):
    /// the collector frame's spacing now varies corridor to corridor, and the residential fabric is a
    /// per-cell plan (its own block size, offsets and street extents) instead of one 96-tile lattice held
    /// in phase across the map. That is a distinct world rule again, so the version — part of the spec —
    /// moves with it. The <b>previous signature — v10</b> was
    /// <c>130EDDFAE2707209F083DAE3007DF38883B819E91BFE687737E576B9CD8B597F</c>. The legacy tile
    /// digests above did not move: this is a pipeline-extent change, and below the product extent the
    /// historical classifier is still the world.
    /// </para>
    /// <para>
    /// It moved again to <b>12</b> for the artery tier (<c>t_d8192baa</c>): the corridor frame now has a
    /// SECOND, wider pass at the target's own arterial interval (768 m = two collector gaps), drawn over
    /// settled land before the collectors. Before it, arterials existed only as the long settlement
    /// connectors of §12.6 — eleven bands across a 425 km² world, i.e. one every 4.8 km — so at city zoom
    /// the network read as a 40-tile highway, then nothing for kilometres, then a 6-tile local: a jump
    /// with no ladder in it. That is a distinct world rule, so the version (part of the spec) moves with
    /// it. The <b>previous signature — v11</b> was
    /// <c>E1830D221BFED97C18EA98CABE4D9D240C9E5658F7A80F6AB8B463D2C4CBC5D6</c>.
    /// </para>
    /// <para>
    /// It moved again to <b>13</b> for the land-use texture (<c>t_1b1372b8</c>): the zoning lattice is
    /// 32 tiles instead of 96 (so a fill changes inside a 64-tile chunk instead of only at a block
    /// edge), and the natural cover that colours unclaimed ground is resolved per tile through a
    /// domain warp instead of sampled from the region biome. Both move the shipped land use, so the
    /// version — part of the spec — moves with them. The <b>previous signature — v12</b> was
    /// <c>93861073C73A40AF4DFB3BE0D15D136B023D47A2621133A26C8BABB6A5D3629A</c>. Note what that
    /// shows: the hash covers the SPEC (version and generation params), not the road or land-use code,
    /// so v12 and a land-use change at 12 hash the same — the version is the only thing that keeps two
    /// different worlds apart, which is why it must move. The legacy tile digests above did not move:
    /// this is a pipeline-extent change, and below the product extent the historical classifier is
    /// still the world.
    /// </para>
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Signature_is_a_pure_function_of_the_generator_spec()
    {
        var map = new MapGenerator().Generate(
            new MapOptions { Width = 256, Height = 256 },
            MapGenerationOptions.Default);

        // UPDATED DELIBERATELY for generator version 14 (land-use zone edges warp at tile scale).
        // A world genuinely changes when a generation rule changes, so its canonical signature must
        // change with it: this pin is a tripwire on the RULE, not a promise that the world equals
        // the previous one. Previous pin (generator 13):
        // B42968ABB035B01ED983C01F69BE33C10B456023DA58C91FC9FAA65ABAAEA813
        Assert.Equal(
            "E42B335F3E8AD592F4C4CD8E6611FEBBC576F9E180F251835293DAAEBDC557F9",
            map.CanonicalSignature);
    }

    /// <summary>
    /// The product extent, end to end: the world is generated as <b>one dense plane</b> at creation
    /// (ticket 0006) rather than classified on demand per chunk, so the grid's count is the whole area and
    /// the store is a dense edit overlay over that same plane. <c>RoadSpacing</c> is set to the world's own
    /// width so the lot list stays tiny on purpose — the point under test is the tile shape, not the lot
    /// pitch.
    ///
    /// <para>
    /// This test <b>does</b> pay the new creation cost at the product extent (one full bulk run, ~256 MB of
    /// plane plus the band working set). That is the accepted trade of the ticket: the cost moved from
    /// every chunk read to boot, and the owner measures it by hand instead of gating on it here.
    /// </para>
    ///
    /// <para>
    /// <b>Scenario, not fast loop.</b> It asserts product-extent geometry — the plane's tile count is
    /// 16,000², the band count is derived from 16,000, and a tile one past the edge must be empty — so
    /// shrinking it would change what it asserts. It is also the single most expensive test in the
    /// project (a full bulk run at the product extent, 213-217 s of CPU), which is exactly why it
    /// belongs in the Scenario tier and not in the unit gate.
    /// </para>
    /// </summary>
    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void Product_world_is_generated_as_one_dense_plane()
    {
        var map = new MapGenerator().Generate(
            new MapOptions { Width = MapOptions.Default.Width, Height = MapOptions.Default.Height },
            new MapGenerationOptions { RoadSpacing = MapOptions.Default.Width, WaterFraction = 0f });

        Assert.Equal((long)MapOptions.Default.Width * MapOptions.Default.Height, map.Tiles.Count);
        Assert.NotNull(map.PipelineRoads);
        Assert.NotNull(map.ChunkStore);
        Assert.True(map.ChunkStore!.IsDense, "a generated world's store must sit on its dense plane");
        // The pipeline ran once per row band at creation, not once per tile and not once per read.
        Assert.Equal(
            BulkTileGenerator.BandCount(MapOptions.Default.Height, BulkTileGenerator.DefaultBandTiles),
            map.PipelineExecutions);
        Assert.True((map.FlagsAt(new TileCoord(0, 0)) & (TileFlags.Land | TileFlags.Water)) != 0);
        Assert.True((map.FlagsAt(new TileCoord(1000, 500)) & (TileFlags.Land | TileFlags.Water)) != 0);
        Assert.Equal(TileFlags.None, map.FlagsAt(new TileCoord(MapOptions.Default.Width, 0)));
    }
}
