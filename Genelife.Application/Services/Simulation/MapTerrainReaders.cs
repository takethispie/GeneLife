using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Appearance;
using Genelife.Api.Consumption;
using Genelife.Application.Causes;
using Genelife.Api.DTOs;
using Genelife.Api.Social;
using Genelife.Appearance;
using Genelife.Api.Persistence;
using Genelife.Api.Snapshots;
using Genelife.Api.Commands;
using Genelife.Api.Repositories;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
using Genelife.Consumption;
using Genelife.Components.Employment;
using Genelife.Components.Family;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Components.Social;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Housing;
using Genelife.Life;
using Genelife.Map;
using Genelife.Map.Store;
using Genelife.Map.Store.Commands;
using Genelife.Messages.Events;
using Genelife.Player;
using Genelife.Social;
using Genelife.Application.Systems;
using Genelife.Values;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Services;

/// <summary>
/// The map terrain read models: the manifest, the chunk page and the chunk-revision
/// page the client draws from, plus the per-chunk building plane they carry.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class MapTerrainReaders
{
    private readonly SimulationEngine engine;

    public MapTerrainReaders(SimulationEngine engine) => this.engine = engine;

    // The generated plane is the only state this class reads; the engine owns it and the lock.
    private MapContext? mapContext => engine.MapContextUnlocked;
    private World? world => engine.WorldUnlocked;

    private static List<MapTileRun> BuildMapTileRuns(GeneratedMap layout, MapBounds rect, int originX, int originY)
        => SimulationEngine.BuildMapTileRuns(layout, rect, originX, originY);

    private MapBuildingStatus BuildMapBuilding(NetworkId networkId, Placement placement)
        => engine.BuildMapBuilding(networkId, placement);

    /// <summary>
    /// True when the loaded world's whole-map snapshot path may be materialised.
    /// Above <see cref="MapChunkProtocol.WholeMapSnapshotTileBudget"/> the world is
    /// served by the chunk protocol only, so the whole-map build/broadcast is
    /// skipped rather than materialising an <c>O(area)</c> payload.
    /// </summary>
    public bool IsWholeMapSnapshotSupported()
    {
        return mapContext is null
            || MapChunkProtocol.WholeMapSnapshotSupported(mapContext.Options.Width, mapContext.Options.Height);
    }

    /// <summary>
    /// The world manifest — the client's once-per-session source for the extent,
    /// the chunk size and the encoding version. Fetched once and cached; a change
    /// in <see cref="MapManifest.SpecHash"/> is the client's cache-purge signal.
    /// </summary>
    public MapManifest BuildMapManifest()
    {
        if (mapContext is null)
            return new MapManifest { HasMap = false, Palette = MapPaletteSnapshot.Instance };

        var options = mapContext.Options;
        var bounds = options.Bounds;
        return new MapManifest
        {
            HasMap = true,
            SpecHash = mapContext.Generated.CanonicalSignature,
            Width = options.Width,
            Height = options.Height,
            ChunkSize = MapChunkProtocol.ChunkSize,
            TileEncodingVersion = MapChunkProtocol.TileEncodingVersion,
            MinX = bounds.MinX,
            MinY = bounds.MinY,
            MaxX = bounds.MaxX,
            MaxY = bounds.MaxY,
            ChunksPerSideX = MapChunkProtocol.ChunksPerSide(options.Width),
            ChunksPerSideY = MapChunkProtocol.ChunksPerSide(options.Height),
            // The generator's land-use palette — the client's colour authority (PO ruling
            // 2026-11-30, one tile = one colour). Same object for every world of this generator.
            Palette = MapPaletteSnapshot.Instance
        };
    }

    /// <summary>
    /// Builds the sparse building-id plane for every chunk in the requested rect: one entry per
    /// BUILDING, keyed by the chunk that holds the building's ANCHOR tile. <see cref="MapBuildingTileRef.TileIndex"/>
    /// is chunk-local and row-major (<c>(anchorY - chunkMinY) * ChunkSize + (anchorX - chunkMinX)</c>),
    /// so it matches the client's <c>OccupancyPlane.Decode</c>. Entries are sorted by tile index, so
    /// the payload stays byte-stable for a given <c>(specHash, cx, cy)</c>.
    /// </summary>
    private static Dictionary<(int Cx, int Cy), List<MapBuildingTileRef>> BuildBuildingPlanes(
        IReadOnlyDictionary<NetworkId, Placement> placements,
        MapBounds bounds,
        int cxMin,
        int cyMin,
        int cxMax,
        int cyMax)
    {
        var byChunk = new Dictionary<(int Cx, int Cy), List<MapBuildingTileRef>>();
        foreach (var pair in placements)
        {
            var anchor = pair.Value.Anchor;
            var (cx, cy) = MapChunkProtocol.TileToChunk(anchor.X, anchor.Y, bounds.MinX, bounds.MinY);
            if (cx < cxMin || cy < cyMin || cx > cxMax || cy > cyMax)
                continue;

            var (chunkMinX, chunkMinY, _, _) = MapChunkProtocol.ChunkTileBounds(
                cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);

            if (!byChunk.TryGetValue((cx, cy), out var plane))
                byChunk[(cx, cy)] = plane = new List<MapBuildingTileRef>();

            plane.Add(new MapBuildingTileRef
            {
                TileIndex = (anchor.Y - chunkMinY) * MapChunkProtocol.ChunkSize + (anchor.X - chunkMinX),
                BuildingId = pair.Key.Value
            });
        }

        foreach (var plane in byChunk.Values)
            plane.Sort((a, b) => a.TileIndex.CompareTo(b.TileIndex));

        return byChunk;
    }

    /// <summary>
    /// One viewport's chunks (plus the buildings intersecting the same tile rect,
    /// so tiles and entities share one rect — E-7). Returns <c>null</c> when no
    /// world is loaded; throws <see cref="ArgumentOutOfRangeException"/> when a
    /// chunk address is outside the grid, so the endpoint can answer a defined
    /// 400 rather than a silent empty payload.
    /// </summary>
    public MapChunkBatch? BuildMapChunks(int cxMin, int cyMin, int cxMax, int cyMax)
    {
        if (mapContext is null)
            return null;

        var options = mapContext.Options;
        var bounds = options.Bounds;
        var perSideX = MapChunkProtocol.ChunksPerSide(options.Width);
        var perSideY = MapChunkProtocol.ChunksPerSide(options.Height);

        if (cxMin < 0 || cyMin < 0 || cxMax < cxMin || cyMax < cyMin ||
            cxMax >= perSideX || cyMax >= perSideY)
        {
            throw new ArgumentOutOfRangeException(
                nameof(cxMin),
                $"Chunk range ({cxMin},{cyMin})..({cxMax},{cyMax}) is outside the {perSideX}×{perSideY} grid.");
        }

        var tileMinX = MapChunkProtocol.ChunkOrigin(bounds.MinX, cxMin);
        var tileMinY = MapChunkProtocol.ChunkOrigin(bounds.MinY, cyMin);
        var tileMaxX = Math.Min(MapChunkProtocol.ChunkOrigin(bounds.MinX, cxMax) + MapChunkProtocol.ChunkSize - 1, bounds.MaxX);
        var tileMaxY = Math.Min(MapChunkProtocol.ChunkOrigin(bounds.MinY, cyMax) + MapChunkProtocol.ChunkSize - 1, bounds.MaxY);

        var layout = mapContext.Map.Layout;
        // The world's chunk store — the single owner of the per-chunk revision counters. Null only
        // for a world restored from bytes, which has no store yet (P4's business, not this card's).
        var chunkStore = mapContext.Generated.ChunkStore;
        var batch = new MapChunkBatch
        {
            SpecHash = mapContext.Generated.CanonicalSignature,
            TileEncodingVersion = MapChunkProtocol.TileEncodingVersion,
            ChunkSize = MapChunkProtocol.ChunkSize,
            MinX = tileMinX,
            MinY = tileMinY,
            MaxX = tileMaxX,
            MaxY = tileMaxY
        };

        // LAYER A's sparse building-id plane: one entry per BUILDING whose ANCHOR tile lies in
        // the chunk, keyed by chunk. Precomputed once per batch rather than scanned per chunk.
        var planeByChunk = BuildBuildingPlanes(
            mapContext.Map.Placements, bounds, cxMin, cyMin, cxMax, cyMax);

        for (var cy = cyMin; cy <= cyMax; cy++)
        {
            for (var cx = cxMin; cx <= cxMax; cx++)
            {
                var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(
                    cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);

                var chunk = new MapChunk { Cx = cx, Cy = cy };
                if (layout is not null)
                    chunk.Tiles = BuildMapTileRuns(layout, new MapBounds(minX, minY, maxX, maxY), minX, minY);

                // An EMPTY list is authoritative ("this chunk holds no buildings"); it is never
                // null here because this server DOES publish the plane.
                chunk.BuildingIds = planeByChunk.TryGetValue((cx, cy), out var plane)
                    ? plane
                    : new List<MapBuildingTileRef>();

                // The chunk's per-chunk revision (P1's ChunkStore): an ADDITIVE field. The tile
                // bytes and the encoding version are untouched — a client that predates the field
                // ignores it, and a client that uses it can key its cache on (specHash, cx, cy,
                // revision) and re-fetch only the chunks /chunks/versions reports as changed.
                chunk.Revision = chunkStore is not null
                                 && chunkStore.TryGetRevision(new ChunkKey(cx, cy), out var revision)
                    ? revision
                    : 0;

                batch.Chunks.Add(chunk);
            }
        }

        var rect = new MapBounds(tileMinX, tileMinY, tileMaxX, tileMaxY);
        foreach (var id in mapContext.Map.Placements.Keys.OrderBy(id => id.Value))
        {
            if (mapContext.Map.TryGetPlacement(id, out var placement) && placement.Bounds.Intersects(rect))
                batch.Buildings.Add(BuildMapBuilding(id, placement));
        }

        return batch;
    }

    /// <summary>
    /// The per-chunk revisions of one chunk rectangle, as the dense grid (cold client) or the deltas
    /// since a revision the client already holds — <c>GET /api/map/chunks/versions</c>.
    ///
    /// <para>
    /// This is the cheap half of the cache protocol: it reads one int per chunk from the world's
    /// <c>ChunkStore</c> and <b>never materialises a tile</b>, so an unchanged range is an O(range)
    /// compare and the answer is a few hundred bytes. Returns <c>null</c> when no world is loaded and
    /// throws <see cref="ArgumentOutOfRangeException"/> for an inverted/out-of-grid range, so the
    /// endpoint answers the same defined 400/409 its sibling <c>/chunks</c> does.
    /// </para>
    /// </summary>
    public MapChunkVersions? BuildMapChunkVersions(int x0, int y0, int x1, int y1, int? since)
    {
        if (mapContext is null)
            return null;

        var options = mapContext.Options;
        var perSideX = MapChunkProtocol.ChunksPerSide(options.Width);
        var perSideY = MapChunkProtocol.ChunksPerSide(options.Height);

        if (x0 < 0 || y0 < 0 || x1 < x0 || y1 < y0 || x1 >= perSideX || y1 >= perSideY)
        {
            throw new ArgumentOutOfRangeException(
                nameof(x0),
                $"Chunk range ({x0},{y0})..({x1},{y1}) is outside the {perSideX}×{perSideY} grid.");
        }

        return MapChunkVersionGrid.Build(
            mapContext.Generated.ChunkStore,
            mapContext.Generated.CanonicalSignature,
            options.Version,
            x0,
            y0,
            x1,
            y1,
            since);
    }
}
