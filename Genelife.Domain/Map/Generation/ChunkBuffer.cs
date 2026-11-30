namespace Genelife.Map.Generation;

/// <summary>
/// A pass's only writable surface: the tiles of one chunk, and nothing else.
///
/// <para>
/// Writes are bounds-checked against <see cref="Bounds"/> on every indexer
/// access, so a pass that tries to write outside its own chunk fails loudly at
/// the write, with the coordinate and the chunk it belonged to. That is the
/// framework half of the cross-chunk guarantee in
/// <c>docs/research/world-generation/04-minecraft-style-pipeline/README.md</c>
/// §5.2: cross-chunk content must travel as data (a feature list resolved by a
/// deterministic merge), never as a poke into a neighbour's buffer.
/// </para>
///
/// <para>
/// The byte values are the pass's own vocabulary — a <see cref="LayerId"/>
/// states which one. The buffer is deliberately not enumerable by a dictionary:
/// iteration is row-major over <see cref="Bounds"/>, which is part of the
/// determinism contract (§6.3).
/// </para>
/// </summary>
public sealed class ChunkBuffer
{
    private readonly byte[] values;

    public ChunkBuffer(LayerId layer, MapBounds bounds)
    {
        if (bounds.Width <= 0 || bounds.Height <= 0)
            throw new ArgumentOutOfRangeException(nameof(bounds), bounds, "A chunk buffer needs a non-empty tile region.");

        Layer = layer;
        Bounds = bounds;
        values = new byte[bounds.Area];
    }

    public LayerId Layer { get; }

    public MapBounds Bounds { get; }

    public int Width => Bounds.Width;

    public int Height => Bounds.Height;

    /// <summary>Reads/writes a tile of this chunk. A coordinate outside <see cref="Bounds"/> throws.</summary>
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

    /// <summary>The raw row-major bytes. Read-only: values change only through the bounds-checked indexers.</summary>
    public ReadOnlySpan<byte> Span => values;

    /// <summary>Fills the whole chunk with one value (a pass that has no opinion about a tile).</summary>
    public void Fill(byte value) => values.AsSpan().Fill(value);

    /// <summary>
    /// True when a coordinate is inside this chunk. Exposed so a pass can shape
    /// its own loops without catching an exception; writing is still checked.
    /// </summary>
    public bool Contains(int x, int y) =>
        x >= Bounds.MinX && x <= Bounds.MaxX && y >= Bounds.MinY && y <= Bounds.MaxY;

    private int Index(int x, int y)
    {
        if (!Contains(x, y))
        {
            throw new ChunkWriteOutOfBoundsException(
                $"Pass touched tile ({x},{y}) but owns only chunk {Bounds} (layer {Layer}). " +
                "Cross-chunk content must be emitted as a feature record and merged deterministically; " +
                "a pass may never write outside its own chunk.");
        }

        return (y - Bounds.MinY) * Bounds.Width + (x - Bounds.MinX);
    }
}

/// <summary>Thrown when a pass attempts to write a tile outside the chunk it owns.</summary>
public sealed class ChunkWriteOutOfBoundsException : InvalidOperationException
{
    public ChunkWriteOutOfBoundsException(string message) : base(message)
    {
    }
}