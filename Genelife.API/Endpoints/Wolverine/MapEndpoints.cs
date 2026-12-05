using Genelife.Api.Auth;
using Genelife.Api.Commands;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Map;
using Genelife.Map.Store.Commands;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Wolverine.Http;

namespace Genelife.Api.Endpoints.Wolverine;

public static class MapEndpoints
{
    [WolverineGet("/api/map")]
    public static MapStatus GetMap(SimulationManager simulationManager) =>
        simulationManager.GetMapStatus();

    [WolverinePost("/api/map/create")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static async Task<IResult> CreateMap(
        CreateMapRequest request,
        SimulationManager simulationManager,
        IConnectionRegistry connections,
        HttpContext http)
    {
        const int minimumDimension = 64;
        // Phase 4: the 64..512 per-side cap is replaced by a TILE BUDGET so the
        // product extent (MapOptions.Default) is legal but a larger request is
        // still bounded. The bound is DERIVED from the config, never restated
        // (the V3 rule), so a resize moves it automatically.
        var maximumTiles = (long)Genelife.Map.MapOptions.Default.Width *
                           Genelife.Map.MapOptions.Default.Height;
        // One population rule for every creation path (t_2f5f2dff): the ceiling and the
        // default both live in WorldPopulation, which POST /api/simulation/start also
        // resolves through.
        const int maximumPopulation = WorldPopulation.Maximum;

        if (request.Width < minimumDimension || request.Height < minimumDimension)
        {
            return Results.BadRequest(new
            {
                message = $"Width and height must each be at least {minimumDimension} tiles."
            });
        }

        var requestedTiles = (long)request.Width * request.Height;
        if (requestedTiles > maximumTiles)
        {
            return Results.BadRequest(new
            {
                message = $"{request.Width}x{request.Height} = {requestedTiles} tiles exceeds the " +
                          $"{maximumTiles}-tile world budget."
            });
        }

        if (request.Population < 0 || request.Population > maximumPopulation)
        {
            return Results.BadRequest(new
            {
                message = $"Population must be between 0 and {maximumPopulation}."
            });
        }

        if (request.Adults is < 0 || request.Children is < 0)
            return Results.BadRequest(new { message = "Adults and children cannot be negative." });

        if ((request.Adults ?? 0) > request.Population || (request.Children ?? 0) > request.Population)
            return Results.BadRequest(new { message = "Adults and children cannot exceed the population." });

        if (simulationManager.HasMap && !request.Confirm)
        {
            return Results.Conflict(new
            {
                message = "A map already exists; confirmation is required.",
                requiresConfirmation = true
            });
        }

        var issuedBy = http.User.Identity?.Name ?? "admin";

        try
        {
            var playerIds = connections.GetPlayerIds();
            var result = await simulationManager.CreateMap(request, playerIds, issuedBy, http.RequestAborted);
            return Results.Ok(result);
        }
        catch (WorldResetConfirmationRequiredException)
        {
            return Results.Conflict(new
            {
                message = "A map already exists; confirmation is required.",
                requiresConfirmation = true
            });
        }
        catch (InvalidOperationException ex)
        {
            return Results.BadRequest(new { message = ex.Message });
        }
        catch (Exception ex)
        {
            return Results.Problem(
                title: "World creation failed",
                detail: ex.Message,
                statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    [WolverineGet("/api/map/snapshot")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult GetSnapshot(
        SimulationManager simulationManager,
        RequestRateLimiter rateLimiter,
        HttpContext http)
    {
        var key = http.User.Identity?.Name
            ?? http.Connection.RemoteIpAddress?.ToString()
            ?? "anonymous";

        if (!rateLimiter.TryAcquire($"map-snapshot:{key}", maxPerWindow: 10, window: TimeSpan.FromSeconds(1)))
            return Results.StatusCode(StatusCodes.Status429TooManyRequests);

        // The whole-map snapshot is O(area) (~11 GB of runs at 32000²) and is not
        // served above the tile budget; a client must use the chunk protocol. A
        // defined 409 is honest where a tiles-less 200 would be a silent lie.
        var manifest = simulationManager.GetMapManifest();
        if (manifest.HasMap && !MapChunkProtocol.WholeMapSnapshotSupported(manifest.Width, manifest.Height))
        {
            return Results.Conflict(new
            {
                code = "map-too-large",
                message = $"The whole-map snapshot is not served for worlds above " +
                          $"{MapChunkProtocol.WholeMapSnapshotTileBudget} tiles; use the chunk protocol.",
                manifest = "/api/map/manifest",
                chunks = "/api/map/chunks"
            });
        }

        return Results.Ok(simulationManager.GetMapSnapshot());
    }

    /// <summary>
    /// The world manifest — fetched once per session and cached. The snapshot
    /// protocol is versioned configuration, not a feature flag: the whole-map
    /// <c>/api/map/snapshot</c> path is retained alongside these chunk endpoints.
    /// </summary>
    [WolverineGet("/api/map/manifest")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult GetManifest(SimulationManager simulationManager) =>
        Results.Ok(simulationManager.GetMapManifest());

    /// <summary>
    /// One viewport's tiles, addressed by a chunk rectangle. The client derives
    /// the chunk set from its camera rect (no round trip) and issues ONE request
    /// per viewport rather than one per chunk. Chunks carry chunk-local RLE runs;
    /// buildings intersecting the same tile rect ride the same response so tiles
    /// and entities never tear at the viewport edge.
    ///
    /// Failure semantics are defined (E-10): an inverted/out-of-grid range is a
    /// 400, no world is a 409, and a stale <paramref name="specHash"/> is a 409
    /// that tells the client to re-fetch the manifest.
    /// </summary>
    [WolverineGet("/api/map/chunks")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult GetChunks(
        int cxMin,
        int cyMin,
        int cxMax,
        int cyMax,
        string? specHash,
        SimulationManager simulationManager)
    {
        var manifest = simulationManager.GetMapManifest();
        if (!manifest.HasMap)
            return Results.Conflict(new { code = "no-map", message = "No map is loaded." });

        if (specHash is not null && !string.Equals(specHash, manifest.SpecHash, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new
            {
                code = "spec-mismatch",
                message = "The world was regenerated; re-fetch the manifest.",
                specHash = manifest.SpecHash
            });
        }

        if (cxMin > cxMax || cyMin > cyMax)
            return Results.BadRequest(new { code = "invalid-range", message = "Chunk range is inverted." });

        if (cxMin < 0 || cyMin < 0 || cxMax >= manifest.ChunksPerSideX || cyMax >= manifest.ChunksPerSideY)
        {
            return Results.BadRequest(new
            {
                code = "out-of-range",
                message = $"Chunk range ({cxMin},{cyMin})..({cxMax},{cyMax}) is outside the " +
                          $"{manifest.ChunksPerSideX}×{manifest.ChunksPerSideY} grid."
            });
        }

        var batch = simulationManager.GetMapChunks(cxMin, cyMin, cxMax, cyMax);
        return batch is null
            ? Results.Conflict(new { code = "no-map", message = "No map is loaded." })
            : Results.Ok(batch);
    }

    /// <summary>
    /// The per-chunk <b>revisions</b> of one chunk rectangle — the cheap cache probe beside
    /// <c>/api/map/chunks</c>.
    ///
    /// <para><c>since</c> omitted or 0: the <b>dense</b> grid, one revision per chunk, rows
    /// <c>y0..y1</c> outer and <c>x0..x1</c> inner (the client's own row-major order), so a cold
    /// client seeds <c>(specHash, revision)</c> cache keys in one round trip.</para>
    ///
    /// <para><c>since=R</c>: only the chunks whose revision is <b>greater than R</b>, as
    /// <c>changed: [[cx, cy, revision]]</c>; when none moved the answer is
    /// <c>{ specHash, layoutVersion, now, unchanged: true }</c> and the client keeps its cache.
    /// <c>now</c> is the world's current global edit revision — send it back as the next
    /// <c>since</c>.</para>
    ///
    /// <para>The payload is always 2D (floors are a building property, not a map axis) and carries
    /// no tiles: the server compares one int per chunk, so polling a parked viewport is cheap.
    /// Failure semantics match <c>/chunks</c>: 400 for an inverted/out-of-grid range, 409 for no
    /// world, and 409 for a stale <paramref name="specHash"/>.</para>
    /// </summary>
    [WolverineGet("/api/map/chunks/versions")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult GetChunkVersions(
        int x0,
        int y0,
        int x1,
        int y1,
        int? since,
        string? specHash,
        SimulationManager simulationManager)
    {
        var manifest = simulationManager.GetMapManifest();
        if (!manifest.HasMap)
            return Results.Conflict(new { code = "no-map", message = "No map is loaded." });

        if (specHash is not null && !string.Equals(specHash, manifest.SpecHash, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new
            {
                code = "spec-mismatch",
                message = "The world was regenerated; re-fetch the manifest.",
                specHash = manifest.SpecHash
            });
        }

        if (x1 < x0 || y1 < y0)
            return Results.BadRequest(new { code = "invalid-range", message = "Chunk range is inverted." });

        if (x0 < 0 || y0 < 0 || x1 >= manifest.ChunksPerSideX || y1 >= manifest.ChunksPerSideY)
        {
            return Results.BadRequest(new
            {
                code = "out-of-range",
                message = $"Chunk range ({x0},{y0})..({x1},{y1}) is outside the " +
                          $"{manifest.ChunksPerSideX}×{manifest.ChunksPerSideY} grid."
            });
        }

        var versions = simulationManager.GetMapChunkVersions(x0, y0, x1, y1, since);
        return versions is null
            ? Results.Conflict(new { code = "no-map", message = "No map is loaded." })
            : Results.Ok(versions);
    }

    /// <summary>
    /// Applies one <b>terrain mutation command</b> — the one path by which the world's ground changes
    /// after generation (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P3). Body:
    /// <see cref="MapEditRequest"/> (a tile rectangle + a ground-cover name); answer:
    /// <see cref="MapEditResponse"/> (<c>{ accepted, editRevision, tilesChanged, chunksTouched }</c>).
    ///
    /// <para>
    /// <b>Synchronous on purpose.</b> The <c>202 Accepted + /api/commands/{id}</c> shape is V7-T2's
    /// contract and does not exist in this codebase; at this size (one command ≤ one chunk) a 200 with
    /// the applied result is the honest shape, and the deviation is stated in the PR.
    /// </para>
    ///
    /// <para>
    /// <b>Refusals are values, not 500s.</b> The command layer validates bounds, the ground-cover domain,
    /// building occupancy and the area cap <i>before</i> appending anything, and answers a structured
    /// refusal; this endpoint maps it to <c>422</c> with the code and the offending tile/count. Nothing
    /// was written, so <c>editRevision</c> in the body is the world's unchanged revision.
    /// </para>
    ///
    /// <para>
    /// <b>Admin, like the other map mutation.</b> <c>/api/map/create</c> is the only other endpoint that
    /// changes the world, and it is <see cref="AuthPolicies.Admin"/>; terrain painting is tooling today,
    /// not a player action, so it uses the same policy rather than inventing one.
    /// </para>
    /// </summary>
    [WolverinePost("/api/map/edits")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static IResult PostEdit(MapEditRequest request, SimulationManager simulationManager)
    {
        if (!TryParseGroundCover(request.Value, out var value))
        {
            return Results.UnprocessableEntity(new MapEditResponse
            {
                Refusal = new MapEditRefusal
                {
                    Code = "unknown-value",
                    Message = $"'{request.Value}' is not a ground-cover name; use soil, pave, water, none, " +
                              "occupied or reserved."
                }
            });
        }

        var command = TerrainEditCommand.PaintGround(
            new MapBounds(request.MinX, request.MinY, request.MaxX, request.MaxY),
            value);

        var result = simulationManager.ApplyTerrainEdit(command);
        if (result is null)
            return Results.Conflict(new { code = "no-map", message = "No map is loaded." });

        var response = ToResponse(result);
        return result.Accepted ? Results.Ok(response) : Results.UnprocessableEntity(response);
    }

    /// <summary>
    /// The wire's closed ground-cover vocabulary → <see cref="TileFlags"/>. <c>soil</c> is bare land,
    /// <c>pave</c> is a road surface over land; the other four names exist so the command layer can
    /// refuse them <b>by name</b> (water is the PO ruling's control) instead of the edge silently
    /// dropping them.
    /// </summary>
    private static bool TryParseGroundCover(string? name, out TileFlags value)
    {
        switch (name?.Trim().ToLowerInvariant())
        {
            case "soil":
                value = TileFlags.Land;
                return true;
            case "pave":
                value = TileFlags.Land | TileFlags.Road;
                return true;
            case "water":
                value = TileFlags.Water;
                return true;
            case "none":
                value = TileFlags.None;
                return true;
            case "occupied":
                value = TileFlags.Occupied;
                return true;
            case "reserved":
                value = TileFlags.Reserved;
                return true;
            default:
                value = TileFlags.None;
                return false;
        }
    }

    private static MapEditResponse ToResponse(TerrainEditResult result)
    {
        var response = new MapEditResponse
        {
            Accepted = result.Accepted,
            EditRevision = result.EditRevision,
            TilesChanged = result.TilesChanged,
            ChunksTouched = result.ChunksTouched
        };

        if (result.Refusal is { } refusal)
        {
            response.Refusal = new MapEditRefusal
            {
                Code = RefusalCode(refusal.Code),
                Message = refusal.Message,
                X = refusal.Tile?.X,
                Y = refusal.Tile?.Y,
                Count = refusal.Count
            };
        }

        return response;
    }

    private static string RefusalCode(TerrainEditRefusalCode code) => code switch
    {
        TerrainEditRefusalCode.InvalidRect => "invalid-rect",
        TerrainEditRefusalCode.OutOfBounds => "out-of-bounds",
        TerrainEditRefusalCode.NotGroundCover => "not-ground-cover",
        TerrainEditRefusalCode.Occupied => "occupied",
        TerrainEditRefusalCode.AreaTooLarge => "area-too-large",
        _ => "refused"
    };

    /// <summary>
    /// The coarse world overview raster (one dominant-terrain code per chunk).
    /// Fetched once when the map opens, on its own endpoint rather than riding the
    /// manifest, and stable for a given spec hash.
    /// </summary>
    [WolverineGet("/api/map/overview")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult GetOverview(string? specHash, SimulationManager simulationManager)
    {
        var manifest = simulationManager.GetMapManifest();
        if (!manifest.HasMap)
            return Results.Conflict(new { code = "no-map", message = "No map is loaded." });

        if (specHash is not null && !string.Equals(specHash, manifest.SpecHash, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new
            {
                code = "spec-mismatch",
                message = "The world was regenerated; re-fetch the manifest.",
                specHash = manifest.SpecHash
            });
        }

        var overview = simulationManager.GetMapOverview();
        return overview is null
            ? Results.Conflict(new { code = "no-map", message = "No map is loaded." })
            : Results.Ok(overview);
    }

    /// <summary>
    /// The world land-use raster (one palette fill index per <see cref="MapChunkProtocol.LandUseTilesPerPixel"/>-tile
    /// cell — 16 tiles/cell, so 1000×1000 on the product world) — the whole-world
    /// GROUND COLOUR, as opposed to the overview's built-density class. Fetched once when the
    /// map opens, on its own endpoint, and stable for a given spec hash.
    ///
    /// A cell's <c>fill</c> is the 0-based index into the manifest's palette
    /// (<c>MapManifest.palette.fills</c>), so a client colours the ground with the generator's
    /// own ~50-fill palette instead of inventing classes. The cells ride as a row-major RLE of
    /// <c>(length, fill)</c> integer pairs (<c>runs</c>) on a grid that is FINER than the chunk
    /// grid; the pitch is published in <c>tilesPerPixel</c> and must not be inferred from the
    /// chunk size. The built-density overview is unchanged, so this channel purges no chunk cache —
    /// only the client's own land-use raster, which <c>landUseEncodingVersion</c> versions.
    /// </summary>
    [WolverineGet("/api/map/landuse")]
    [Authorize(Policy = AuthPolicies.Player)]
    public static IResult GetLandUse(string? specHash, SimulationManager simulationManager)
    {
        var manifest = simulationManager.GetMapManifest();
        if (!manifest.HasMap)
            return Results.Conflict(new { code = "no-map", message = "No map is loaded." });

        if (specHash is not null && !string.Equals(specHash, manifest.SpecHash, StringComparison.OrdinalIgnoreCase))
        {
            return Results.Conflict(new
            {
                code = "spec-mismatch",
                message = "The world was regenerated; re-fetch the manifest.",
                specHash = manifest.SpecHash
            });
        }

        var landUse = simulationManager.GetMapLandUse();
        return landUse is null
            ? Results.Conflict(new { code = "no-map", message = "No map is loaded." })
            : Results.Ok(landUse);
    }

    /// <summary>
    /// The building index — and, when <paramref name="ids"/> is supplied, the BATCH DETAIL read.
    ///
    /// <para>No <paramref name="ids"/>: every placement in the world, unchanged (the index the
    /// client fetches once at map open).</para>
    ///
    /// <para><paramref name="ids"/>: the details of exactly those buildings, comma-separated —
    /// one call returns the hovered + selected + neighbour set instead of one coalesced GET per id.
    /// UNKNOWN ids are skipped, never a 404: a mixed known/unknown set answers the known subset.
    /// Order follows the request, duplicates are collapsed.</para>
    ///
    /// <para><paramref name="since"/>: only buildings whose per-building <c>revision</c> is
    /// GREATER than the supplied value. With no ids it filters the whole index, so a whole-screen
    /// read can use one number.</para>
    /// </summary>
    [WolverineGet("/api/map/buildings")]
    public static List<MapBuildingStatus> GetBuildings(
        string? ids,
        int? since,
        SimulationManager simulationManager)
    {
        var all = simulationManager.GetMapStatus().BuildingList;

        if (string.IsNullOrWhiteSpace(ids))
            return since is null
                ? all
                : all.Where(building => building.Revision > since.Value).ToList();

        var wanted = new List<ulong>();
        var seen = new HashSet<ulong>();
        foreach (var raw in ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            // An unparseable or zero token is an UNKNOWN id — skipped, not a 400.
            if (!ulong.TryParse(raw, out var id) || id == 0 || !seen.Add(id))
                continue;
            wanted.Add(id);
        }

        var result = simulationManager.GetMapBuildings(wanted);
        if (since is not null)
            result = result.Where(building => building.Revision > since.Value).ToList();
        return result;
    }

    [WolverineGet("/api/map/buildings/{networkId}")]
    public static IResult GetBuilding(ulong networkId, SimulationManager simulationManager)
    {
        var building = simulationManager.GetMapBuilding(networkId);
        return building is null
            ? Results.NotFound(new { message = "Building not found" })
            : Results.Ok(building);
    }

    [WolverineGet("/api/map/viewport")]
    public static IResult GetViewport(
        int minX,
        int minY,
        int maxX,
        int maxY,
        SimulationManager simulationManager)
    {
        if (minX > maxX || minY > maxY)
            return Results.BadRequest(new { message = "Invalid viewport bounds" });

        var viewport = simulationManager.GetMapViewport(minX, minY, maxX, maxY);
        return viewport is null
            ? Results.BadRequest(new { message = "Viewport is outside the map or exceeds the tile budget" })
            : Results.Ok(viewport);
    }

    [WolverineGet("/api/map/health")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static MapHealthStatus GetHealth(SimulationManager simulationManager) =>
        simulationManager.GetMapHealth();

    [WolverineGet("/api/map/metrics")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static IReadOnlyList<Genelife.Application.Systems.MapMetricsSnapshot> GetMetrics(SimulationManager simulationManager) =>
        simulationManager.GetMapMetrics();

    [WolverinePost("/api/map/buildings/{networkId}/relocate")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static IResult RelocateBuilding(
        ulong networkId,
        RelocateBuildingRequest request,
        SimulationEngine engine,
        HttpContext http)
    {
        var command = new RelocateBuildingCommand(
            Guid.NewGuid(),
            http.User.Identity?.Name ?? "admin",
            networkId,
            request.X,
            request.Y,
            request.EntryX,
            request.EntryY);
        var commandId = engine.EnqueueAdminCommand(command);
        return Results.Accepted($"/api/commands/{commandId}", new { commandId });
    }

    [WolverinePost("/api/map/buildings/{networkId}/place")]
    [Authorize(Policy = AuthPolicies.Admin)]
    public static IResult PlaceBuilding(
        ulong networkId,
        PlaceBuildingRequest request,
        SimulationEngine engine,
        HttpContext http)
    {
        var command = new PlaceBuildingCommand(
            Guid.NewGuid(),
            http.User.Identity?.Name ?? "admin",
            networkId,
            request.X,
            request.Y,
            request.Width,
            request.Height,
            request.EntryX,
            request.EntryY);
        var commandId = engine.EnqueueAdminCommand(command);
        return Results.Accepted($"/api/commands/{commandId}", new { commandId });
    }
}

public sealed record PlaceBuildingRequest(
    int X,
    int Y,
    int Width,
    int Height,
    int EntryX,
    int EntryY);

public sealed record RelocateBuildingRequest(
    int X,
    int Y,
    int EntryX,
    int EntryY);
