using System.Security.Cryptography;

namespace Genelife.Map.Generation;

/// <summary>The order in which the harness visits chunks. The world must not depend on it.</summary>
public enum ChunkOrder
{
    /// <summary>y outer, x inner — the historical row-major order.</summary>
    RowMajor,

    /// <summary>x outer, y inner.</summary>
    ColumnMajor,

    /// <summary>A deterministic Fisher–Yates shuffle (seeded by the PRNG, never <c>System.Random</c>).</summary>
    Shuffled
}

/// <summary>
/// A dense tile region — the harness's "finished world" for the region under
/// test. In production the world is never a flat array (Rule 1); this exists so
/// two render strategies can be compared tile by tile.
/// </summary>
public sealed class WorldSurface
{
    private readonly byte[] values;

    public WorldSurface(MapBounds bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(bounds), bounds, "A surface needs a non-empty tile region.");

        Bounds = bounds;
        values = new byte[bounds.Area];
    }

    public MapBounds Bounds { get; }

    public byte this[int x, int y]
    {
        get => values[Index(x, y)];
        set => values[Index(x, y)] = value;
    }

    public byte this[TileCoord tile]
    {
        get => values[Index(tile.X, tile.Y)];
        set => values[Index(tile.X, tile.Y)] = value;
    }

    public ReadOnlySpan<byte> Span => values;

    /// <summary>Row-major SHA-256 of the region — the digest the golden pins use.</summary>
    public string Sha256Hex() => Convert.ToHexString(SHA256.HashData(values));

    /// <summary>Tile-by-tile comparison, reporting the first difference (which is what a failing test needs).</summary>
    public bool ContentEquals(WorldSurface other, out string difference)
    {
        if (other is null)
            throw new ArgumentNullException(nameof(other));

        if (!Bounds.Equals(other.Bounds))
        {
            difference = $"regions differ: {Bounds} vs {other.Bounds}";
            return false;
        }

        for (var y = Bounds.MinY; y <= Bounds.MaxY; y++)
        {
            for (var x = Bounds.MinX; x <= Bounds.MaxX; x++)
            {
                if (this[x, y] != other[x, y])
                {
                    difference = $"first difference at ({x},{y}): {this[x, y]} vs {other[x, y]}";
                    return false;
                }
            }
        }

        difference = string.Empty;
        return true;
    }

    private int Index(int x, int y)
    {
        if (x < Bounds.MinX || x > Bounds.MaxX || y < Bounds.MinY || y > Bounds.MaxY)
            throw new ArgumentOutOfRangeException(nameof(x), $"({x},{y}) is outside the region {Bounds}.");

        return (y - Bounds.MinY) * Bounds.Width + (x - Bounds.MinX);
    }
}

/// <summary>The result of one harness render.</summary>
public sealed class WorldRender
{
    public required WorldSurface Surface { get; init; }

    public required int ChunkSize { get; init; }

    public required ChunkOrder Order { get; init; }

    public required int ChunkCount { get; init; }
}

/// <summary>
/// The determinism harness (<c>docs/research/world-generation/04-minecraft-style-pipeline/README.md</c>
/// §6.4): renders the same region through the pass pipeline under a chosen chunk
/// size and chunk order, then lets a test compare the results.
///
/// <para>
/// This is the only place in the codebase that runs the pipeline chunk-wise
/// across a region, and it exists so the two cross-chunk tests have something to
/// compare. Both tests are deliberately blunt: same seed, same passes, different
/// scheduling — any difference means a pass depends on something it must not.
/// </para>
/// </summary>
public static class DeterminismHarness
{
    /// <summary>The chunk grid of a region: <c>ceil(width / chunkSize)</c> by <c>ceil(height / chunkSize)</c> cells.</summary>
    public static IReadOnlyList<(int X, int Y)> ChunkOrigins(
        MapBounds world,
        int chunkSize,
        ChunkOrder order,
        ulong shuffleSeed = 0)
    {
        if (chunkSize <= 0)
            throw new ArgumentOutOfRangeException(nameof(chunkSize), chunkSize, "chunkSize must be positive.");

        var columns = (world.Width + chunkSize - 1) / chunkSize;
        var rows = (world.Height + chunkSize - 1) / chunkSize;
        var origins = new List<(int X, int Y)>(columns * rows);

        switch (order)
        {
            case ChunkOrder.RowMajor:
                for (var cy = 0; cy < rows; cy++)
                    for (var cx = 0; cx < columns; cx++)
                        origins.Add((cx, cy));
                break;

            case ChunkOrder.ColumnMajor:
                for (var cx = 0; cx < columns; cx++)
                    for (var cy = 0; cy < rows; cy++)
                        origins.Add((cx, cy));
                break;

            case ChunkOrder.Shuffled:
                for (var cy = 0; cy < rows; cy++)
                    for (var cx = 0; cx < columns; cx++)
                        origins.Add((cx, cy));

                var random = new Xoshiro256StarStar(shuffleSeed);
                for (var i = origins.Count - 1; i > 0; i--)
                {
                    var j = random.NextInt(i + 1);
                    (origins[i], origins[j]) = (origins[j], origins[i]);
                }

                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(order), order, "Unknown chunk order.");
        }

        return origins;
    }

    /// <summary>The tile rectangle of chunk <c>(chunkX, chunkY)</c>, clipped to the region's edge chunks.</summary>
    public static MapBounds ChunkBounds(MapBounds world, int chunkSize, int chunkX, int chunkY)
    {
        var minX = world.MinX + chunkX * chunkSize;
        var minY = world.MinY + chunkY * chunkSize;
        var maxX = Math.Min(minX + chunkSize - 1, world.MaxX);
        var maxY = Math.Min(minY + chunkSize - 1, world.MaxY);
        return new MapBounds(minX, minY, maxX, maxY);
    }

    /// <summary>
    /// Renders the whole region chunk by chunk. <paramref name="surface"/> may be
    /// supplied by the caller — a test that needs to model a misbehaving pass
    /// reaching around the API hands it the destination up front — otherwise the
    /// harness allocates it.
    /// </summary>
    public static WorldRender Render(
        PassContext context,
        PassPipeline pipeline,
        int chunkSize,
        ChunkOrder order,
        WorldSurface? surface = null,
        ulong shuffleSeed = 0)
    {
        ArgumentNullException.ThrowIfNull(context);
        ArgumentNullException.ThrowIfNull(pipeline);

        var world = context.Bounds;
        surface ??= new WorldSurface(world);

        if (!surface.Bounds.Equals(world))
            throw new ArgumentException(
                $"The supplied surface is {surface.Bounds} but the context's world is {world}; they must be the same region.",
                nameof(surface));

        var origins = ChunkOrigins(world, chunkSize, order, shuffleSeed);
        var terminal = pipeline.TerminalLayer;

        foreach (var (chunkX, chunkY) in origins)
        {
            var bounds = ChunkBounds(world, chunkSize, chunkX, chunkY);
            var layers = pipeline.Execute(context, bounds);
            var chunk = layers.Read(terminal);

            for (var y = bounds.MinY; y <= bounds.MaxY; y++)
            {
                for (var x = bounds.MinX; x <= bounds.MaxX; x++)
                    surface[x, y] = chunk[x, y];
            }
        }

        return new WorldRender
        {
            Surface = surface,
            ChunkSize = chunkSize,
            Order = order,
            ChunkCount = origins.Count
        };
    }
}