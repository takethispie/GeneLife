using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Arch.Core;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Map;
using Genelife.Map;
using Genelife.TestSupport;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;

namespace Genelife.UnitTests.Endpoints.Wolverine;

/// <summary>
/// End-to-end contract for the agents' draw-position read,
/// <c>GET /api/genoses/positions</c>.
///
/// <para>
/// This endpoint is its OWN resource, separate from the map protocol: no spec
/// hash, no chunk encoding, no manifest entry. This suite is its own self-test —
/// it is verified independently of the map's Godot
/// <c>MapProtocolSelfTest</c> (which this change does not touch).
/// </para>
///
/// <para>
/// The read is served from the LIVE simulation world, so it returns real
/// positions regardless of whether the Marten read-model backfill (#154) has
/// landed; the first test asserts the positions are real, not a plausible
/// zero, before anything builds on them.
/// </para>
/// </summary>
[Trait("Category", "Integration")]
public sealed class GenosPositionsEndpointTests : IClassFixture<TestApplicationFactory>
{
    private readonly TestApplicationFactory factory;
    private readonly JwtTokenService tokenService;

    public GenosPositionsEndpointTests(TestApplicationFactory fixture)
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

    private static CreateMapRequest Request(int seed, int width, int height, int population, bool confirm = true) =>
        new(seed, width, height, population, seed, null, null, confirm);

    private async Task<HttpClient> CreateWorldAsync(int width, int height, int population, int seed)
    {
        var client = CreateClient(AdminToken());
        await client.PostAsync("/api/simulation/start", null, CancellationToken);

        var created = await client.PostAsJsonAsync(
            "/api/map/create", Request(seed, width, height, population), CancellationToken);
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        return client;
    }

    private async Task<GenosPositionBatch> GetPositionsAsync(
        HttpClient client, int? minX = null, int? minY = null, int? maxX = null, int? maxY = null)
    {
        var query = minX is null
            ? "/api/genoses/positions"
            : $"/api/genoses/positions?minX={minX}&minY={minY}&maxX={maxX}&maxY={maxY}";
        var batch = await client.GetFromJsonAsync<GenosPositionBatch>(query, CancellationToken);
        Assert.NotNull(batch);
        return batch!;
    }

    /// <summary>A direct simulation query over the live world — the independent oracle.</summary>
    private static List<(ulong NetworkId, int TileX, int TileY)> QueryWorld(
        SimulationEngine engine, int? minX = null, int? minY = null, int? maxX = null, int? maxY = null)
    {
        return engine.ExecuteWithWorld(world =>
        {
            var results = new List<(ulong, int, int)>();
            var query = new QueryDescription().WithAll<GenName, Needs, CurrentAction, NetworkId, TilePosition>();
            world.Query(in query, (Entity entity, ref GenName _, ref Needs _, ref CurrentAction _, ref NetworkId id, ref TilePosition tile) =>
            {
                if (minX is not null &&
                    (tile.Tile.X < minX || tile.Tile.X > maxX || tile.Tile.Y < minY || tile.Tile.Y > maxY))
                    return;
                results.Add((id.Value, tile.Tile.X, tile.Tile.Y));
            });
            return results;
        });
    }

    // ── AC-1: agents come back with real positions, and the count is the sim's ──

    [Fact]
    public async Task Positions_return_agents_with_real_positions_and_a_tick()
    {
        var client = await CreateWorldAsync(width: 256, height: 256, population: 400, seed: 71);
        var engine = factory.Services.GetRequiredService<SimulationEngine>();

        var batch = await GetPositionsAsync(client);

        var oracle = QueryWorld(engine);
        Assert.True(oracle.Count > 0, "the world generated no agents to read");
        Assert.Equal(oracle.Count, batch.Genoses.Count);
        Assert.True(batch.AsOfTick > 0, "asOfTick must identify a tick, not a plausible zero");

        // #153/#154 made the read model carry positions; the LIVE read must too.
        // The t_9ee2f1ba regression was a full-length array of (0,0) — a plausible
        // zero that "successfully" drew nothing. Assert the positions are DISTINCT,
        // not merely that the array is non-empty.
        var distinct = batch.Genoses.Select(g => (g.X, g.Y)).Distinct().Count();
        Assert.True(distinct > batch.Genoses.Count / 2,
            $"only {distinct}/{batch.Genoses.Count} distinct positions — agents are collapsed");
        Assert.Equal(oracle.Count, batch.Genoses.Select(g => g.NetworkId).Distinct().Count());
    }

    [Fact]
    public async Task Ruled_extent_returns_distinct_positions_not_all_at_the_origin()
    {
        var client = await CreateWorldAsync(
            width: MapOptions.Default.Width, height: MapOptions.Default.Height, population: 5000, seed: 77);

        var batch = await GetPositionsAsync(client);

        Assert.Equal(5000, batch.Genoses.Count);

        // The exact acceptance from t_9ee2f1ba: distinct positions matching the live
        // agents (the earlier verified figure was ~4,921 of 5,000), not 5,000 zeros.
        var distinct = batch.Genoses.Select(g => (g.X, g.Y)).Distinct().Count();
        Assert.True(distinct >= 4900, $"only {distinct}/5000 distinct positions");

        // And the population is clustered in towns, not collapsed onto the origin: the
        // median agent stands well away from (0,0) (the verified median was 145 tiles).
        var distances = batch.Genoses
            .Select(g => Math.Sqrt((double)g.X * g.X + (double)g.Y * g.Y))
            .OrderBy(d => d)
            .ToList();
        var median = distances[distances.Count / 2];
        Assert.True(median > 50, $"median distance from the capital was only {median:F0} tiles");
        Assert.True(batch.Genoses.Any(g => g.X != 0f || g.Y != 0f));
    }

    [Fact]
    public async Task Rect_filter_count_matches_a_direct_simulation_query()
    {
        var client = await CreateWorldAsync(width: 256, height: 256, population: 400, seed: 72);
        var engine = factory.Services.GetRequiredService<SimulationEngine>();

        // Anchor the rect on a real agent so it is never empty by construction.
        var oracle = QueryWorld(engine);
        Assert.NotEmpty(oracle);
        var anchor = oracle[oracle.Count / 2];
        const int half = 8;
        int minX = anchor.TileX - half, minY = anchor.TileY - half;
        int maxX = anchor.TileX + half, maxY = anchor.TileY + half;

        var rect = await GetPositionsAsync(client, minX, minY, maxX, maxY);
        var expected = QueryWorld(engine, minX, minY, maxX, maxY);

        Assert.Equal(expected.Count, rect.Genoses.Count);
        Assert.True(rect.Genoses.Count > 0);
        Assert.Equal(
            expected.Select(e => e.NetworkId).OrderBy(id => id),
            rect.Genoses.Select(g => g.NetworkId).OrderBy(id => id));

        // Every returned position must actually sit inside the rect.
        foreach (var position in rect.Genoses)
        {
            var tile = oracle.Single(o => o.NetworkId == position.NetworkId);
            Assert.InRange(tile.TileX, minX, maxX);
            Assert.InRange(tile.TileY, minY, maxY);
        }
    }

    [Fact]
    public async Task A_rect_covering_the_world_returns_every_agent()
    {
        var client = await CreateWorldAsync(width: 256, height: 256, population: 300, seed: 73);

        var all = await GetPositionsAsync(client);
        var bounded = await GetPositionsAsync(client, -128, -128, 127, 127);

        Assert.Equal(all.Genoses.Count, bounded.Genoses.Count);
        Assert.True(bounded.Genoses.Count > 0);
    }

    // ── Failure modes: a partial or inverted rect is a defined 400 ──────────────

    [Fact]
    public async Task Partial_rect_is_rejected()
    {
        var client = await CreateWorldAsync(width: 128, height: 128, population: 0, seed: 74);

        var response = await client.GetAsync("/api/genoses/positions?minX=-3&minY=-3", CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("incomplete-rect", document.RootElement.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Inverted_rect_is_rejected()
    {
        var client = await CreateWorldAsync(width: 128, height: 128, population: 0, seed: 75);

        var response = await client.GetAsync("/api/genoses/positions?minX=10&minY=10&maxX=1&maxY=1", CancellationToken);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        using var document = JsonDocument.Parse(await response.Content.ReadAsStringAsync(CancellationToken));
        Assert.Equal("invalid-rect", document.RootElement.GetProperty("code").GetString());
    }

    // ── AC-4: payload budget at a representative viewport ───────────────────────

    [Fact]
    public async Task Payload_budget_at_a_representative_viewport()
    {
        // The product extent and population: MapOptions.Default with 5000 agents.
        var client = await CreateWorldAsync(
            width: MapOptions.Default.Width, height: MapOptions.Default.Height, population: 5000, seed: 76);
        var engine = factory.Services.GetRequiredService<SimulationEngine>();

        // A 1080p viewport at 32 px/tile and zoom 0.75 shows ~80×45 tiles.
        const int halfW = 40, halfH = 22;

        // Whole world (no rect): the size a client avoids by always passing a rect.
        var wholeResponse = await client.GetAsync("/api/genoses/positions", CancellationToken);
        var wholeBytes = await wholeResponse.Content.ReadAsByteArrayAsync(CancellationToken);
        var whole = JsonSerializer.Deserialize<GenosPositionBatch>(wholeBytes, JsonOptions)!;

        // A centred view (the typical pan target — the town is at the origin).
        var centred = await GetPositionsAsync(client, -halfW, -halfH, halfW - 1, halfH - 1);
        var centredResponse = await client.GetAsync(
            $"/api/genoses/positions?minX={-halfW}&minY={-halfH}&maxX={halfW - 1}&maxY={halfH - 1}", CancellationToken);
        var centredBytes = await centredResponse.Content.ReadAsByteArrayAsync(CancellationToken);

        // A busy view (worst case): anchor the same rect on a real agent.
        var oracle = QueryWorld(engine);
        Assert.NotEmpty(oracle);
        var anchor = oracle[oracle.Count / 2];
        int minX = anchor.TileX - halfW, minY = anchor.TileY - halfH;
        int maxX = anchor.TileX + halfW, maxY = anchor.TileY + halfH;
        var busy = await GetPositionsAsync(client, minX, minY, maxX, maxY);
        var busyResponse = await client.GetAsync(
            $"/api/genoses/positions?minX={minX}&minY={minY}&maxX={maxX}&maxY={maxY}", CancellationToken);
        var busyBytes = await busyResponse.Content.ReadAsByteArrayAsync(CancellationToken);

        Console.WriteLine(
            $"[genos-positions budget] whole world: {whole.Genoses.Count} agents, {wholeBytes.Length} B; " +
            $"centred 80×45 view: {centred.Genoses.Count} agents, {centredBytes.Length} B; " +
            $"busy 81×45 view @({minX},{minY}): {busy.Genoses.Count} agents, {busyBytes.Length} B; " +
            $"agent tile bbox x[{oracle.Min(o => o.TileX)}..{oracle.Max(o => o.TileX)}] " +
            $"y[{oracle.Min(o => o.TileY)}..{oracle.Max(o => o.TileY)}]");

        Assert.True(wholeBytes.Length > 0);
        Assert.True(centredBytes.Length <= wholeBytes.Length);
        Assert.True(busyBytes.Length <= wholeBytes.Length);
    }

    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
}
