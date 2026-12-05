using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Endpoints.Wolverine;
using Genelife.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

[Trait("Category", "Integration")]
public sealed class MapCreationEndpointTests : IClassFixture<TestApplicationFactory>
{
    private readonly TestApplicationFactory factory;
    private readonly JwtTokenService tokenService;

    public MapCreationEndpointTests(TestApplicationFactory fixture)
    {
        factory = fixture;
        tokenService = factory.Services.GetRequiredService<JwtTokenService>();
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private HttpClient CreateClient(string? token = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = false
        });

        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return client;
    }

    private string AdminToken() => tokenService.CreateToken("admin-1", isAdmin: true).Token;
    private string PlayerToken() => tokenService.CreateToken("player-1", isAdmin: false).Token;

    private static CreateMapRequest Request(bool confirm, int seed = 12, int population = 0) =>
        new(seed, 128, 128, population, seed, null, null, confirm);

    private static Task EnsureSimulationRunning(HttpClient client) =>
        SimulationTestHelpers.EnsureSimulationRunningAsync(client, CancellationToken);

    private static async Task EnsureSimulationStopped(HttpClient client)
    {
        var response = await client.PostAsync("/api/simulation/stop", null, CancellationToken);
        Assert.True(
            response.IsSuccessStatusCode || response.StatusCode == HttpStatusCode.BadRequest,
            $"Could not stop simulation: {(int)response.StatusCode}");
    }

    [Fact]
    public async Task Create_map_requires_admin()
    {
        var anonymous = CreateClient();
        var anonymousResponse = await anonymous.PostAsJsonAsync("/api/map/create", Request(confirm: false), CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        var player = CreateClient(PlayerToken());
        var playerResponse = await player.PostAsJsonAsync("/api/map/create", Request(confirm: false), CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, playerResponse.StatusCode);
    }

    [Fact]
    public async Task Invalid_dimensions_and_population_are_rejected()
    {
        var client = CreateClient(AdminToken());

        var tooSmall = await client.PostAsJsonAsync(
            "/api/map/create",
            new CreateMapRequest(1, 32, 128, 0, 1, null, null, false),
            CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, tooSmall.StatusCode);

        var tooMany = await client.PostAsJsonAsync(
            "/api/map/create",
            new CreateMapRequest(1, 128, 128, 9000, 1, null, null, false),
            CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, tooMany.StatusCode);
    }

    [Fact]
    public async Task Existing_map_requires_confirmation()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var first = await client.PostAsJsonAsync("/api/map/create", Request(confirm: true, seed: 21), CancellationToken);
        Assert.Equal(HttpStatusCode.OK, first.StatusCode);

        var unconfirmed = await client.PostAsJsonAsync("/api/map/create", Request(confirm: false, seed: 22), CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, unconfirmed.StatusCode);

        using var document = JsonDocument.Parse(await unconfirmed.Content.ReadAsStringAsync(CancellationToken));
        Assert.True(document.RootElement.GetProperty("requiresConfirmation").GetBoolean());

        var map = await client.GetFromJsonAsync<MapStatus>("/api/map", CancellationToken);
        Assert.NotNull(map);
        Assert.True(map!.HasMap);
        Assert.Equal(21, map.Seed);
    }

    [Fact]
    public async Task Confirmed_create_returns_result_and_updates_read_models()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var response = await client.PostAsJsonAsync(
            "/api/map/create",
            Request(confirm: true, seed: 31, population: 30),
            CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<CreateMapResult>(cancellationToken: CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(31, result!.Seed);
        Assert.Equal(128, result.Width);
        Assert.Equal(128, result.Height);
        Assert.True(result.Buildings > 0);
        Assert.True(result.Population > 0);
        Assert.Equal(0, result.StartTick);

        var map = await client.GetFromJsonAsync<MapStatus>("/api/map", CancellationToken);
        Assert.NotNull(map);
        Assert.True(map!.HasMap);
        Assert.Equal(31, map.Seed);

        var world = await client.GetFromJsonAsync<WorldDataStatus>("/api/data", CancellationToken);
        Assert.NotNull(world);
        Assert.True(world!.IsRunning);
        Assert.True(world.Genoses.Count >= result.Population);
    }

    [Fact]
    public async Task Create_map_without_an_existing_map_skips_confirmation()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);
        await EnsureSimulationStopped(client);

        var response = await client.PostAsJsonAsync(
            "/api/map/create",
            Request(confirm: false, seed: 41),
            CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<CreateMapResult>(cancellationToken: CancellationToken);
        Assert.NotNull(result);
        Assert.Equal(41, result!.Seed);

        var status = await client.GetAsync("/api/simulation/status", CancellationToken);
        Assert.Equal(HttpStatusCode.OK, status.StatusCode);
    }

    [Fact]
    public async Task Whole_map_snapshot_is_refused_above_the_tile_budget()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        // 512×513 = 262,656 tiles — just over the 262,144-tile whole-map budget.
        var created = await client.PostAsJsonAsync(
            "/api/map/create",
            new CreateMapRequest(51, 512, 513, 0, 51, null, null, true),
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var player = CreateClient(PlayerToken());
        var response = await player.GetAsync("/api/map/snapshot", CancellationToken);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("map-too-large", document.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Whole_map_snapshot_is_served_within_the_tile_budget()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var created = await client.PostAsJsonAsync(
            "/api/map/create",
            new CreateMapRequest(52, 128, 128, 0, 52, null, null, true),
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var player = CreateClient(PlayerToken());
        var response = await player.GetAsync("/api/map/snapshot", CancellationToken);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Start_after_a_populated_world_does_not_empty_it()
    {
        var client = CreateClient(AdminToken());

        // A populated fixture, but a tenth of the product population — below the density
        // guard's large-population floor (WorldPopulation.Default / 5), so it derives from
        // the product default instead of pinning a number that fitted an older one.
        var created = await client.PostAsJsonAsync(
            "/api/map/create",
            new CreateMapRequest(61, 256, 256, WorldPopulation.Default / 10, 61, null, null, true),
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        // The engine is already running with a real population, so /start is the
        // already-running 400 (never the old empty-world 409, removed by t_2f5f2dff)
        // and must not wipe people: a start creates a world's content, it does not
        // replace a running world.
        var start = await client.PostAsync("/api/simulation/start", null, CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, start.StatusCode);

        var world = await client.GetFromJsonAsync<WorldDataStatus>("/api/data", CancellationToken);
        Assert.NotNull(world);
        Assert.True(world!.IsRunning);
        Assert.True(
            world.Genoses.Count >= WorldPopulation.Default / 10,
            $"Population shrank to {world.Genoses.Count} after /start");
    }

    [Fact]
    public async Task LandUse_requires_authentication()
    {
        var anonymous = CreateClient();
        var response = await anonymous.GetAsync("/api/map/landuse", CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task LandUse_raster_is_served_for_a_player_and_matches_the_manifest()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var created = await client.PostAsJsonAsync(
            "/api/map/create",
            new CreateMapRequest(71, 256, 256, 0, 71, null, null, true),
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var player = CreateClient(PlayerToken());
        var manifest = await player.GetFromJsonAsync<MapManifest>("/api/map/manifest", CancellationToken);
        var landUse = await player.GetFromJsonAsync<MapLandUse>("/api/map/landuse", CancellationToken);

        Assert.NotNull(manifest);
        Assert.NotNull(landUse);
        Assert.Equal(manifest!.SpecHash, landUse!.SpecHash);
        Assert.Equal(MapChunkProtocol.LandUseEncodingVersion, landUse.LandUseEncodingVersion);

        // The ground raster is FINER than the chunk grid (16 tiles/cell, not 64), and says so.
        Assert.Equal(MapChunkProtocol.LandUseTilesPerPixel, landUse.TilesPerPixel);
        Assert.Equal(MapChunkProtocol.LandUseCellsPerSide(manifest.Width), landUse.Columns);
        Assert.Equal(MapChunkProtocol.LandUseCellsPerSide(manifest.Height), landUse.Rows);
        Assert.True(landUse.Columns > manifest.ChunksPerSideX,
            $"the land-use raster ({landUse.Columns}) is not finer than the chunk grid ({manifest.ChunksPerSideX})");
        Assert.NotNull(manifest.Palette);
        Assert.NotEmpty(landUse.Runs);
        Assert.Equal(0, landUse.Runs.Count % 2);

        // Every run covers a valid span and carries an index into the manifest's own palette.
        long covered = 0;
        for (var i = 0; i < landUse.Runs.Count; i += 2)
        {
            var length = landUse.Runs[i];
            var fill = landUse.Runs[i + 1];
            Assert.InRange(length, 1, landUse.Columns);
            Assert.InRange(fill, 0, manifest.Palette!.FillCount - 1);
            Assert.True(covered % landUse.Columns + length <= landUse.Columns,
                $"run {i / 2} crosses a row boundary");
            covered += length;
        }

        Assert.Equal((long)landUse.Columns * landUse.Rows, covered);

        // A stale spec hash is refused so the client re-fetches the manifest.
        var stale = await player.GetAsync("/api/map/landuse?specHash=deadbeef", CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    /// <summary>
    /// The cache probe beside <c>/chunks</c>: a cold client gets the DENSE per-chunk revision grid in
    /// the client's row-major order, a client that already holds a revision gets <c>unchanged</c> (no
    /// grid, no tiles), and the failure semantics match its sibling (<c>409</c> stale spec, <c>400</c>
    /// inverted/out-of-grid). The per-chunk <c>revision</c> also rides <c>/chunks</c>, additively.
    /// </summary>
    [Fact]
    public async Task Chunk_versions_answer_a_dense_grid_then_unchanged()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var created = await client.PostAsJsonAsync(
            "/api/map/create",
            Request(confirm: true, seed: 91, population: 0),
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var player = CreateClient(PlayerToken());
        var manifest = await player.GetFromJsonAsync<MapManifest>("/api/map/manifest", CancellationToken);
        Assert.NotNull(manifest);

        var status = await player.GetFromJsonAsync<MapStatus>("/api/map", CancellationToken);
        Assert.NotNull(status);

        var x1 = manifest!.ChunksPerSideX - 1;
        var y1 = manifest.ChunksPerSideY - 1;

        // 1. Cold client: the dense grid, one row per chunk row, one entry per chunk.
        var denseResponse = await player.GetAsync(
            $"/api/map/chunks/versions?x0=0&y0=0&x1={x1}&y1={y1}&specHash={manifest.SpecHash}",
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, denseResponse.StatusCode);

        var denseBody = await denseResponse.Content.ReadAsStringAsync(CancellationToken);
        var dense = await denseResponse.Content.ReadFromJsonAsync<MapChunkVersions>(CancellationToken);
        Assert.NotNull(dense);
        Assert.Equal(manifest.SpecHash, dense!.SpecHash);
        Assert.Equal(status!.LayoutVersion, dense.LayoutVersion);
        Assert.NotNull(dense.Grid);
        Assert.Equal(manifest.ChunksPerSideY, dense.Grid!.Count);
        Assert.All(dense.Grid, row => Assert.Equal(manifest.ChunksPerSideX, row.Count));
        Assert.All(dense.Grid, row => Assert.All(row, revision => Assert.Equal(0, revision)));
        Assert.Null(dense.Changed);
        Assert.False(dense.Unchanged);

        // A fresh world has no edits, and the payload carries no tiles — it is a handful of ints.
        Assert.Equal(0, dense.Now);
        Assert.DoesNotContain("\"tiles\"", denseBody);

        // 2. A client that already holds a revision polls the range: nothing here has moved past it
        //    (a fresh world is at 0), so the answer is the empty `unchanged` marker and the client
        //    keeps every cached chunk.
        var idle = await player.GetFromJsonAsync<MapChunkVersions>(
            $"/api/map/chunks/versions?x0=0&y0=0&x1={x1}&y1={y1}&since=1",
            CancellationToken);
        Assert.NotNull(idle);
        Assert.True(idle!.Unchanged);
        Assert.Null(idle.Grid);
        Assert.Null(idle.Changed);

        // 3. The added per-chunk revision rides /chunks, and agrees with the grid.
        var batch = await player.GetFromJsonAsync<MapChunkBatch>(
            $"/api/map/chunks?cxMin=0&cyMin=0&cxMax={x1}&cyMax={y1}",
            CancellationToken);
        Assert.NotNull(batch);
        Assert.All(batch!.Chunks, chunk => Assert.Equal(0, chunk.Revision));

        // 4. Failure semantics are the sibling endpoint's: stale spec, inverted, out of grid.
        var stale = await player.GetAsync(
            $"/api/map/chunks/versions?x0=0&y0=0&x1=0&y1=0&specHash=deadbeef",
            CancellationToken);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var inverted = await player.GetAsync("/api/map/chunks/versions?x0=1&y0=0&x1=0&y1=0", CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, inverted.StatusCode);

        var outside = await player.GetAsync(
            $"/api/map/chunks/versions?x0=0&y0=0&x1={manifest.ChunksPerSideX}&y1=0",
            CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, outside.StatusCode);
    }

    /// <summary>
    /// Layer A's sparse plane must be ON the wire: every chunk carries one entry per anchored
    /// building (an empty list is authoritative, never null), and the whole batch's planes cost no
    /// more than 64 bytes of verbose JSON per building.
    /// </summary>
    [Fact]
    public async Task Chunks_publish_the_sparse_building_id_plane()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var created = await client.PostAsJsonAsync(
            "/api/map/create",
            Request(confirm: true, seed: 91, population: 8),
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var player = CreateClient(PlayerToken());
        var manifest = await player.GetFromJsonAsync<MapManifest>("/api/map/manifest", CancellationToken);
        Assert.NotNull(manifest);

        var batch = await player.GetFromJsonAsync<MapChunkBatch>(
            $"/api/map/chunks?cxMin=0&cyMin=0&cxMax={manifest!.ChunksPerSideX - 1}&cyMax={manifest.ChunksPerSideY - 1}",
            CancellationToken);
        Assert.NotNull(batch);

        var option = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var buildings = 0;
        foreach (var chunk in batch!.Chunks)
        {
            Assert.NotNull(chunk.BuildingIds);
            foreach (var entry in chunk.BuildingIds!)
            {
                Assert.InRange(entry.TileIndex, 0, MapChunkProtocol.ChunkSize * MapChunkProtocol.ChunkSize - 1);
                Assert.NotEqual(0UL, entry.BuildingId);
                buildings++;
            }

            if (chunk.BuildingIds!.Count > 0)
            {
                var bytes = JsonSerializer.Serialize(chunk.BuildingIds, option).Length;
                Assert.True(
                    bytes <= 64 * chunk.BuildingIds!.Count,
                    $"chunk({chunk.Cx},{chunk.Cy}) plane costs {bytes} B for {chunk.BuildingIds!.Count} buildings");
            }
        }

        Assert.Equal(batch.Buildings.Count, buildings);
        Assert.True(buildings > 0, "the chunk batch published no building ids");
    }

    /// <summary>
    /// `?ids=` is the batch detail read: one call answers the hovered + selected + neighbour set,
    /// UNKNOWN ids are skipped rather than 404ing, and `since` filters on the per-building revision.
    /// </summary>
    [Fact]
    public async Task Batch_building_read_answers_a_mixed_known_and_unknown_set()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var created = await client.PostAsJsonAsync(
            "/api/map/create",
            Request(confirm: true, seed: 81, population: 8),
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var player = CreateClient(PlayerToken());
        var all = await player.GetFromJsonAsync<List<MapBuildingStatus>>("/api/map/buildings", CancellationToken);
        Assert.NotNull(all);
        Assert.True(all!.Count >= 3);
        Assert.All(all, building => Assert.True(building.Revision > 0, "a building published revision 0"));
        Assert.All(all, building => Assert.True(
            building.Floors is >= 1,
            $"building {building.NetworkId} ({building.Kind}) published floors={building.Floors?.ToString() ?? "null"}"));

        var chosen = all.Take(3).ToList();
        var requested = string.Join(',', chosen.Select(building => building.NetworkId).Append(987_654_321UL));

        var batch = await player.GetFromJsonAsync<List<MapBuildingStatus>>(
            $"/api/map/buildings?ids={requested}", CancellationToken);
        Assert.NotNull(batch);
        Assert.Equal(chosen.Select(building => building.NetworkId), batch!.Select(building => building.NetworkId));
        // The whole-index read above and the `?ids=` read both carry the floor count (card t_059c0c14).
        Assert.All(batch, building => Assert.True(
            building.Floors is >= 1,
            $"building {building.NetworkId} lost its floors on the ?ids= read"));

        // `since` at the current maximum revision answers nothing: nothing has moved since.
        var maxRevision = chosen.Max(building => building.Revision);
        var fresh = await player.GetFromJsonAsync<List<MapBuildingStatus>>(
            $"/api/map/buildings?ids={string.Join(',', chosen.Select(building => building.NetworkId))}&since={maxRevision}",
            CancellationToken);
        Assert.NotNull(fresh);
        Assert.Empty(fresh!);
    }

    /// <summary>
    /// The per-building revision is on the wire and MOVES across an attribute write: that is what
    /// lets a client replace one cached detail record without purging its chunk cache.
    /// </summary>
    [Fact]
    public async Task Detail_revision_moves_across_an_attribute_write()
    {
        var client = CreateClient(AdminToken());
        await EnsureSimulationRunning(client);

        var created = await client.PostAsJsonAsync(
            "/api/map/create",
            Request(confirm: true, seed: 82, population: 8),
            CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var player = CreateClient(PlayerToken());
        var all = await player.GetFromJsonAsync<List<MapBuildingStatus>>("/api/map/buildings", CancellationToken);
        Assert.NotNull(all);
        var property = all!.First(building => building.Kind == "Residential");

        var before = await player.GetFromJsonAsync<MapBuildingStatus>(
            $"/api/map/buildings/{property.NetworkId}", CancellationToken);
        Assert.NotNull(before);
        Assert.True(before!.Revision > 0);

        var patch = await client.PatchAsJsonAsync(
            $"/api/housing/properties/{property.NetworkId}",
            new UpdatePropertyRequest("Renamed by t_6090bf22", null, null),
            CancellationToken);
        Assert.Equal(HttpStatusCode.Accepted, patch.StatusCode);

        using var document = JsonDocument.Parse(await patch.Content.ReadAsStringAsync(CancellationToken));
        await WaitForCommandResultAsync(client, document.RootElement.GetProperty("commandId").GetGuid());

        var after = await player.GetFromJsonAsync<MapBuildingStatus>(
            $"/api/map/buildings/{property.NetworkId}", CancellationToken);
        Assert.NotNull(after);
        Assert.Equal("Renamed by t_6090bf22", after!.Name);
        Assert.True(
            after.Revision > before.Revision,
            $"revision did not move across an attribute write ({before.Revision} -> {after.Revision})");
    }

    private static async Task<JsonElement> WaitForCommandResultAsync(HttpClient client, Guid commandId)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            var response = await client.GetAsync($"/api/commands/{commandId}", CancellationToken);
            if (response.StatusCode == HttpStatusCode.OK)
            {
                using var document = JsonDocument.Parse(
                    await response.Content.ReadAsStringAsync(CancellationToken));
                return document.RootElement.Clone();
            }

            await Task.Delay(25, CancellationToken);
        }

        throw new TimeoutException($"Command {commandId} was not applied in time.");
    }
}
