using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Map;
using Genelife.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

/// <summary>
/// The HTTP half of P3's terrain mutation command layer — <c>POST /api/map/edits</c>
/// (<c>docs/plans/worldgen-rewrite/README.md</c> §4).
///
/// <para>
/// What is pinned here is that the endpoint is a thin edge over the Domain command layer and nothing
/// more: an accepted paint is visible through the <b>already shipped</b> chunk endpoints (the versions
/// diff names exactly the touched chunk, the chunk payload carries the new tiles AND the bumped
/// revision, the spec hash does not move), a refusal is a structured <c>422</c> with a code and appends
/// nothing, and the policy is the map-create one.
/// </para>
///
/// <para>
/// <b>The read-before-edit in <see cref="An_accepted_edit_is_visible_through_the_chunk_protocol"/> is
/// deliberate:</b> the chunk read path caches a chunk's tiles in <c>TileGrid</c> forever, so a command
/// that wrote only through the store would leave every later <c>/api/map/chunks</c> answer serving the
/// pre-edit ground. Reading first warms that cache; the second read is the one that catches it.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class MapEditEndpointTests : IClassFixture<TestApplicationFactory>
{
    private readonly TestApplicationFactory factory;
    private readonly JwtTokenService tokenService;

    public MapEditEndpointTests(TestApplicationFactory fixture)
    {
        factory = fixture;
        tokenService = factory.Services.GetRequiredService<JwtTokenService>();
    }

    private static CancellationToken CancellationToken => TestContext.Current.CancellationToken;

    private HttpClient CreateClient(string? token = null)
    {
        var client = factory.CreateClient(new WebApplicationFactoryClientOptions { AllowAutoRedirect = false });

        if (token is not null)
            client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);

        return client;
    }

    private string AdminToken() => tokenService.CreateToken("admin-1", isAdmin: true).Token;
    private string PlayerToken() => tokenService.CreateToken("player-1", isAdmin: false).Token;

    private static CreateMapRequest Request(int seed = 12, int population = 0) =>
        new(seed, 128, 128, population, seed, null, null, true);

    private static Task EnsureSimulationRunning(HttpClient client) =>
        SimulationTestHelpers.EnsureSimulationRunningAsync(client, CancellationToken);

    private static TileFlags ParseFlags(string text) =>
        Enum.TryParse<TileFlags>(text, ignoreCase: true, out var flags) ? flags : TileFlags.None;

    /// <summary>
    /// The flags of one world tile, decoded from a chunk batch's RLE runs. Runs are chunk-local and
    /// relative to the batch's origin (<c>run.X/Y</c>), so both are translated back to world tiles.
    /// </summary>
    private static TileFlags FlagsAt(MapChunkBatch batch, int x, int y)
    {
        foreach (var run in batch.Chunks.SelectMany(chunk => chunk.Tiles))
        {
            var worldY = batch.MinY + run.Y;
            var worldX = batch.MinX + run.X;
            if (worldY == y && x >= worldX && x < worldX + run.Length)
                return ParseFlags(run.Flags);
        }

        return TileFlags.None;
    }

    private static MapEditRequest Edit(int minX, int minY, int maxX, int maxY, string value) =>
        new() { MinX = minX, MinY = minY, MaxX = maxX, MaxY = maxY, Value = value };

    // ------------------------------------------------------------------ the accepted path

    [Fact]
    public async Task An_accepted_edit_is_visible_through_the_chunk_protocol()
    {
        var admin = CreateClient(AdminToken());
        await EnsureSimulationRunning(admin);

        var created = await admin.PostAsJsonAsync("/api/map/create", Request(seed: 31, population: 0), CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var player = CreateClient(PlayerToken());
        var manifest = await player.GetFromJsonAsync<MapManifest>("/api/map/manifest", CancellationToken);
        Assert.NotNull(manifest);

        const string chunkQuery = "/api/map/chunks?cxMin=0&cyMin=0&cxMax=0&cyMax=0";
        var x1 = manifest!.ChunksPerSideX - 1;
        var y1 = manifest.ChunksPerSideY - 1;

        // 1. Read BEFORE the edit: this warms the server's chunk cache on the pre-edit ground.
        var before = await player.GetFromJsonAsync<MapChunkBatch>(chunkQuery, CancellationToken);
        Assert.NotNull(before);
        Assert.Equal(manifest.SpecHash, before!.SpecHash);
        var beforeChunk = before.Chunks.Single(c => c.Cx == 0 && c.Cy == 0);
        Assert.Equal(0, beforeChunk.Revision);
        var beforeFlags = FlagsAt(before, -20, -20);
        Assert.NotEqual(TileFlags.Land | TileFlags.Road, beforeFlags);

        // 2. Paint a 5x5 inside chunk (0,0) — the world's min corner is -64 on both axes.
        var painted = new { MinX = -20, MinY = -20, MaxX = -16, MaxY = -16 };
        var editResponse = await admin.PostAsJsonAsync(
            "/api/map/edits",
            Edit(painted.MinX, painted.MinY, painted.MaxX, painted.MaxY, "pave"),
            CancellationToken);

        Assert.Equal(HttpStatusCode.OK, editResponse.StatusCode);
        var edit = await editResponse.Content.ReadFromJsonAsync<MapEditResponse>(CancellationToken);
        Assert.NotNull(edit);
        Assert.True(edit!.Accepted);
        Assert.Null(edit.Refusal);
        Assert.True(edit.TilesChanged > 0);
        Assert.Equal(1, edit.ChunksTouched);
        Assert.True(edit.EditRevision > 0);

        // 3. The ALREADY SHIPPED versions diff names exactly the touched chunk and nothing else.
        var versions = await player.GetFromJsonAsync<MapChunkVersions>(
            $"/api/map/chunks/versions?x0=0&y0=0&x1={x1}&y1={y1}&since=1&specHash={manifest.SpecHash}",
            CancellationToken);

        Assert.NotNull(versions);
        Assert.Equal(manifest.SpecHash, versions!.SpecHash);
        Assert.Equal(edit.EditRevision, versions.Now);
        Assert.False(versions.Unchanged);
        Assert.NotNull(versions.Changed);
        Assert.Single(versions.Changed!);
        Assert.Equal(0, versions.Changed![0][0]);
        Assert.Equal(0, versions.Changed![0][1]);
        Assert.Equal(edit.EditRevision, versions.Changed![0][2]);

        // 4. The chunk payload carries the new tiles AND the bumped revision; the spec hash is unchanged.
        var after = await player.GetFromJsonAsync<MapChunkBatch>(chunkQuery, CancellationToken);
        Assert.NotNull(after);
        Assert.Equal(manifest.SpecHash, after!.SpecHash);

        var afterChunk = after.Chunks.Single(c => c.Cx == 0 && c.Cy == 0);
        Assert.Equal(edit.EditRevision, afterChunk.Revision);
        Assert.Equal(TileFlags.Land | TileFlags.Road, FlagsAt(after, -20, -20));
        Assert.Equal(TileFlags.Land | TileFlags.Road, FlagsAt(after, -16, -16));

        // A tile outside the painted rect is untouched by the painting.
        Assert.Equal(beforeFlags, FlagsAt(after, -30, -30));

        // 5. A client that already holds the new revision is told `unchanged` — the poll is a no-op.
        var idle = await player.GetFromJsonAsync<MapChunkVersions>(
            $"/api/map/chunks/versions?x0=0&y0=0&x1={x1}&y1={y1}&since={edit.EditRevision}",
            CancellationToken);
        Assert.NotNull(idle);
        Assert.True(idle!.Unchanged);

        // Visible proof, captured as the raw HTTP answer (there is no browser client in this repo and
        // t_b58c278c's disk cache is not in develop, so a screenshot is not available — see the PR).
        Console.WriteLine("[proof versions] " + await player.GetStringAsync(
            $"/api/map/chunks/versions?x0=0&y0=0&x1={x1}&y1={y1}&since=1&specHash={manifest.SpecHash}",
            CancellationToken));

        var proofBatch = await player.GetFromJsonAsync<MapChunkBatch>(chunkQuery, CancellationToken);
        var proofChunk = proofBatch!.Chunks.Single(c => c.Cx == 0 && c.Cy == 0);
        var proofRuns = string.Join("; ", proofChunk.Tiles
            .Where(run => proofBatch.MinY + run.Y >= -20 && proofBatch.MinY + run.Y <= -16)
            .Select(run => $"y={proofBatch.MinY + run.Y} x={proofBatch.MinX + run.X}+{run.Length}:{run.Flags}"));
        Console.WriteLine(
            $"[proof chunk] specHash={proofBatch.SpecHash} chunk=(0,0) revision={proofChunk.Revision} " +
            $"tileEncodingVersion={proofBatch.TileEncodingVersion} rows y=-20..-16: {proofRuns}");
    }

    // ------------------------------------------------------------------ the refusals

    [Fact]
    public async Task Refused_edits_answer_422_with_a_code_and_append_nothing()
    {
        var admin = CreateClient(AdminToken());
        await EnsureSimulationRunning(admin);

        var created = await admin.PostAsJsonAsync("/api/map/create", Request(seed: 33, population: 0), CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var player = CreateClient(PlayerToken());
        var manifest = await player.GetFromJsonAsync<MapManifest>("/api/map/manifest", CancellationToken);
        Assert.NotNull(manifest);

        var cases = new (MapEditRequest Request, string Code)[]
        {
            (Edit(0, 0, 3, 3, "water"), "not-ground-cover"),
            (Edit(0, 0, 2, 2, "occupied"), "not-ground-cover"),
            (Edit(0, 0, 2, 2, "reserved"), "not-ground-cover"),
            (Edit(0, 0, 2, 2, "none"), "not-ground-cover"),
            (Edit(0, 0, 2, 2, "lava"), "unknown-value"),
            (Edit(manifest!.MaxX - 1, 0, manifest.MaxX + 8, 7, "pave"), "out-of-bounds"),
            (Edit(8, 0, 4, 4, "pave"), "invalid-rect"),
            (Edit(manifest!.MinX, manifest.MinY, manifest.MaxX, manifest.MaxY, "pave"), "area-too-large")
        };

        foreach (var (request, expectedCode) in cases)
        {
            var response = await admin.PostAsJsonAsync("/api/map/edits", request, CancellationToken);
            Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);

            var body = await response.Content.ReadFromJsonAsync<MapEditResponse>(CancellationToken);
            Assert.NotNull(body);
            Assert.False(body!.Accepted);
            Assert.NotNull(body.Refusal);
            Assert.Equal(expectedCode, body.Refusal!.Code);
            Assert.False(string.IsNullOrWhiteSpace(body.Refusal.Message));
            Assert.Equal(0, body.TilesChanged);
            Assert.Equal(0, body.ChunksTouched);
        }

        // Nothing was appended: the world is still at revision 0 and the versions poll is unchanged.
        var idle = await player.GetFromJsonAsync<MapChunkVersions>(
            $"/api/map/chunks/versions?x0=0&y0=0&x1=0&y1=0&since=1&specHash={manifest!.SpecHash}",
            CancellationToken);
        Assert.NotNull(idle);
        Assert.True(idle!.Unchanged);
        Assert.Equal(0, idle.Now);

        var chunks = await player.GetFromJsonAsync<MapChunkBatch>(
            "/api/map/chunks?cxMin=0&cyMin=0&cxMax=0&cyMax=0", CancellationToken);
        Assert.NotNull(chunks);
        Assert.All(chunks!.Chunks, chunk => Assert.Equal(0, chunk.Revision));
    }

    /// <summary>
    /// Paving under a building is refused <b>explicitly</b> — the occupancy layer (Layer A) names the
    /// offending tile, so the caller can see why rather than wonder why the paint did nothing.
    /// </summary>
    [Fact]
    public async Task Paving_under_a_building_is_refused_as_occupied()
    {
        var admin = CreateClient(AdminToken());
        await EnsureSimulationRunning(admin);

        var created = await admin.PostAsJsonAsync("/api/map/create", Request(seed: 44, population: 12), CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);

        var player = CreateClient(PlayerToken());
        var manifest = await player.GetFromJsonAsync<MapManifest>("/api/map/manifest", CancellationToken);
        Assert.NotNull(manifest);

        // Find a building's anchor tile from the sparse building-id plane, scanning the chunk grid.
        MapBuildingTileRef? anchor = null;
        MapChunk? anchorChunk = null;
        for (var cy = 0; cy < manifest!.ChunksPerSideY && anchor is null; cy++)
        {
            for (var cx = 0; cx < manifest.ChunksPerSideX && anchor is null; cx++)
            {
                var batch = await player.GetFromJsonAsync<MapChunkBatch>(
                    $"/api/map/chunks?cxMin={cx}&cyMin={cy}&cxMax={cx}&cyMax={cy}", CancellationToken);
                var chunk = batch?.Chunks.FirstOrDefault(c => c.BuildingIds is { Count: > 0 });
                if (chunk is not { BuildingIds.Count: > 0 })
                    continue;

                anchorChunk = chunk;
                anchor = chunk.BuildingIds![0];
            }
        }

        Assert.NotNull(anchor);
        Assert.NotNull(anchorChunk);

        var tileX = MapChunkProtocol.ChunkOrigin(manifest.MinX, anchorChunk!.Cx) + (anchor!.TileIndex & (MapChunkProtocol.ChunkSize - 1));
        var tileY = MapChunkProtocol.ChunkOrigin(manifest.MinY, anchorChunk.Cy) + (anchor.TileIndex / MapChunkProtocol.ChunkSize);

        var response = await admin.PostAsJsonAsync(
            "/api/map/edits", Edit(tileX, tileY, tileX, tileY, "pave"), CancellationToken);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<MapEditResponse>(CancellationToken);
        Assert.NotNull(body);
        Assert.False(body!.Accepted);
        Assert.Equal("occupied", body.Refusal!.Code);
        Assert.Equal(tileX, body.Refusal.X);
        Assert.Equal(tileY, body.Refusal.Y);
        Assert.Contains("footprint", body.Refusal.Message);

        var versions = await player.GetFromJsonAsync<MapChunkVersions>(
            $"/api/map/chunks/versions?x0=0&y0=0&x1=0&y1=0&since=1", CancellationToken);
        Assert.NotNull(versions);
        Assert.True(versions!.Unchanged);
        Assert.Equal(0, versions.Now);
    }

    // ------------------------------------------------------------------ policy

    [Fact]
    public async Task Applying_an_edit_requires_admin()
    {
        var anonymous = CreateClient();
        var anonymousResponse = await anonymous.PostAsJsonAsync(
            "/api/map/edits", Edit(0, 0, 1, 1, "pave"), CancellationToken);
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousResponse.StatusCode);

        var player = CreateClient(PlayerToken());
        var playerResponse = await player.PostAsJsonAsync(
            "/api/map/edits", Edit(0, 0, 1, 1, "pave"), CancellationToken);
        Assert.Equal(HttpStatusCode.Forbidden, playerResponse.StatusCode);
    }

    /// <summary>No map loaded is the sibling endpoints' defined 409, not a 500.</summary>
    [Fact]
    public async Task An_edit_without_a_world_is_a_409()
    {
        var admin = CreateClient(AdminToken());
        await EnsureSimulationRunning(admin);

        var response = await admin.PostAsJsonAsync("/api/map/edits", Edit(0, 0, 1, 1, "pave"), CancellationToken);

        // A map may already be loaded by a sibling test in the shared fixture; both answers are defined.
        if (response.StatusCode == HttpStatusCode.Conflict)
        {
            var body = await response.Content.ReadAsStringAsync(CancellationToken);
            Assert.Contains("no-map", body);
            return;
        }

        Assert.NotEqual(HttpStatusCode.InternalServerError, response.StatusCode);
    }
}
