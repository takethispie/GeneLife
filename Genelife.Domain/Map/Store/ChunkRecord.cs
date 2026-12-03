using System.Buffers.Binary;
using System.Text;

namespace Genelife.Map.Store;

/// <summary>
/// One chunk's tiles as a palette plus bit-packed indices — the baked record of
/// <c>docs/research/grid-map-mutation.md</c> §3 ("palette + packed bits per chunk, the scheme
/// Minecraft uses for its sections").
///
/// <para>
/// <b>Layout is chunk-local and fixed.</b> A record carries the chunk's own extent
/// (<see cref="Width"/> × <see cref="Height"/>, at most 64 × 64) and packs tiles in
/// <b>chunk-local row-major order</b> — never <c>y * WorldWidth + x</c>, so growing the world never
/// reindexes a stored record. The tiles packed are exactly the <see cref="MapBounds"/> rectangle the
/// generator rendered, so an edge chunk (clipped to the world) is a smaller rectangle, not a padded one.
/// </para>
///
/// <para>
/// <b>Widths: 4-bit floor, 12-bit ceiling.</b> The writer picks the narrowest width that holds its
/// palette (≤ 16 distinct values → 4 bits, ≤ 256 → 8, else 12). The <b>reader does not assume the
/// writer's choice</b>: it takes the width and the palette from the record itself, so a reader tolerates
/// a palette larger — or a width wider — than the writer it was built against produced. That is the
/// forward-compatibility rule the design asks for, and it is what lets a future writer pad without
/// breaking today's reader.
/// </para>
///
/// <para>
/// <b>Canonical bytes.</b> <see cref="Bytes"/> is the record's one and only serialisation, so
/// "compacting twice yields identical bytes" is a byte comparison and not a property-by-property walk:
/// </para>
/// <code>
/// offset 0      byte    record version (1)
/// offset 1      byte    width      (1..64)
/// offset 2      byte    height     (1..64)
/// offset 3      byte    index width in bits (4, 8 or 12)
/// offset 4..5   ushort  palette length in entries (LE)
/// offset 6..7   ushort  word count (LE)
/// offset 8      byte[]  palette, ascending, one byte per tile value
/// ...           ulong[] indices, little-endian, packed contiguously
/// </code>
/// </summary>
public sealed class ChunkRecord
{
    /// <summary>Layout version of the record's own bytes (not the wire's <c>TileEncodingVersion</c>).</summary>
    public const int RecordVersion = 1;

    /// <summary>The narrowest index width this format permits (a chunk may carry a single value).</summary>
    public const int MinIndexBits = 4;

    /// <summary>
    /// The widest index width this format permits. A palette may hold up to 2^12 = 4096 entries; a
    /// tile value wider than that is a different format, not a wider palette.
    /// </summary>
    public const int MaxIndexBits = 12;

    /// <summary>Maximum palette entries representable at <see cref="MaxIndexBits"/>.</summary>
    public const int MaxPaletteEntries = 1 << MaxIndexBits;

    private const int HeaderBytes = 8;

    private readonly byte[] palette;
    private readonly ulong[] words;
    private readonly byte[] bytes;

    private ChunkRecord(int width, int height, int bits, byte[] palette, ulong[] words)
    {
        Width = width;
        Height = height;
        IndexBits = bits;
        this.palette = palette;
        this.words = words;
        bytes = Serialise(width, height, bits, palette, words);
    }

    /// <summary>Tiles per row of the stored rectangle (1..64).</summary>
    public int Width { get; }

    /// <summary>Tiles per column of the stored rectangle (1..64).</summary>
    public int Height { get; }

    /// <summary>Tiles in the record — <c>Width * Height</c>, at most 4096.</summary>
    public int TileCount => Width * Height;

    /// <summary>Bits per packed index: 4, 8 or 12.</summary>
    public int IndexBits { get; }

    /// <summary>Distinct tile values in this chunk, in ascending order.</summary>
    public int PaletteCount => palette.Length;

    /// <summary>The palette, ascending. Index <c>i</c> is the value a packed index <c>i</c> denotes.</summary>
    public ReadOnlySpan<byte> Palette => palette;

    /// <summary>The packed 64-bit words, in order. Exposed for size measurement and diagnostics.</summary>
    public ReadOnlySpan<ulong> Words => words;

    /// <summary>The record's canonical serialisation. Identical tiles and extent produce identical bytes.</summary>
    public ReadOnlySpan<byte> Bytes => bytes;

    /// <summary>
    /// Encodes <paramref name="tiles"/> (chunk-local row-major, exactly <paramref name="width"/> ×
    /// <paramref name="height"/> entries) into a record. Deterministic: the palette is the distinct
    /// values in ascending order and the width is the narrowest that holds it, so two equal tile arrays
    /// always produce identical <see cref="Bytes"/>.
    /// </summary>
    public static ChunkRecord Encode(ReadOnlySpan<TileFlags> tiles, int width, int height)
    {
        if (width is < 1 or > ChunkStore.ChunkSize)
            throw new ArgumentOutOfRangeException(nameof(width), width, "A chunk's width is 1..64 tiles.");
        if (height is < 1 or > ChunkStore.ChunkSize)
            throw new ArgumentOutOfRangeException(nameof(height), height, "A chunk's height is 1..64 tiles.");
        if (tiles.Length != width * height)
            throw new ArgumentException(
                $"expected {width * height} tiles for a {width}x{height} chunk, got {tiles.Length}.", nameof(tiles));

        // Distinct values, ascending. The value domain is the tile-value byte, so at most 256 entries
        // can ever occur and the 12-bit ceiling is unreachable with today's TileFlags — it is kept
        // because the format must describe a palette larger than today's writer produces.
        Span<bool> seen = stackalloc bool[256];
        var count = 0;
        foreach (var tile in tiles)
        {
            if (seen[(byte)tile])
                continue;
            seen[(byte)tile] = true;
            count++;
        }

        var palette = new byte[count];
        var next = 0;
        for (var value = 0; value < 256; value++)
        {
            if (seen[value])
                palette[next++] = (byte)value;
        }

        var bits = IndexBitsFor(count);
        var words = new ulong[WordCount(tiles.Length, bits)];

        // Per-value slot lookup, so packing is O(tiles) not O(tiles * palette).
        Span<int> slotOf = stackalloc int[256];
        for (var i = 0; i < palette.Length; i++)
            slotOf[palette[i]] = i;

        for (var i = 0; i < tiles.Length; i++)
            WriteIndex(words, bits, i, slotOf[(byte)tiles[i]]);

        return new ChunkRecord(width, height, bits, palette, words);
    }

    /// <summary>
    /// Reads a record from its canonical bytes. Validates the header strictly and throws
    /// <see cref="InvalidDataException"/> on a truncated or inconsistent payload rather than returning
    /// half a chunk.
    ///
    /// <para>
    /// The reader takes the width and palette from the payload: it <b>tolerates a palette larger than
    /// this writer produces</b> (any length up to <see cref="MaxPaletteEntries"/>, and a width of 4, 8 or
    /// 12 bits) and rejects only what it cannot describe — a corrupt header, or an index outside the
    /// record's own palette.
    /// </para>
    /// </summary>
    public static ChunkRecord FromBytes(ReadOnlySpan<byte> payload)
    {
        if (payload.Length < HeaderBytes)
            throw new InvalidDataException($"a chunk record needs at least {HeaderBytes} bytes, got {payload.Length}.");

        var version = payload[0];
        if (version != RecordVersion)
            throw new InvalidDataException($"unsupported chunk record version {version}.");

        int width = payload[1];
        int height = payload[2];
        if (width is < 1 or > ChunkStore.ChunkSize || height is < 1 or > ChunkStore.ChunkSize)
            throw new InvalidDataException($"chunk record extent {width}x{height} is not 1..64 on each axis.");

        var bits = payload[3];
        if (bits is not (MinIndexBits or 8 or MaxIndexBits))
            throw new InvalidDataException($"chunk record index width {bits} is not 4, 8 or 12 bits.");

        var paletteCount = BinaryPrimitives.ReadUInt16LittleEndian(payload[4..6]);
        if (paletteCount is < 1 or > MaxPaletteEntries)
            throw new InvalidDataException($"chunk record palette length {paletteCount} is not 1..{MaxPaletteEntries}.");

        var wordCount = BinaryPrimitives.ReadUInt16LittleEndian(payload[6..8]);
        var tiles = width * height;
        var requiredWords = WordCount(tiles, bits);
        if (wordCount < requiredWords)
            throw new InvalidDataException(
                $"chunk record declares {wordCount} words but a {width}x{height} chunk at {bits} bits needs {requiredWords}.");

        var expected = HeaderBytes + paletteCount + wordCount * sizeof(ulong);
        if (payload.Length != expected)
            throw new InvalidDataException(
                $"chunk record length {payload.Length} does not match its header ({expected}).");

        var palette = payload.Slice(HeaderBytes, paletteCount).ToArray();
        var words = new ulong[wordCount];
        var wordBytes = payload.Slice(HeaderBytes + paletteCount, wordCount * sizeof(ulong));
        for (var i = 0; i < wordCount; i++)
            words[i] = BinaryPrimitives.ReadUInt64LittleEndian(wordBytes.Slice(i * sizeof(ulong), sizeof(ulong)));

        return new ChunkRecord(width, height, bits, palette, words);
    }

    /// <summary>
    /// Decodes the record back to chunk-local row-major tiles. Throws <see cref="InvalidDataException"/>
    /// if a packed index names a palette entry that does not exist — a corrupt record must not silently
    /// produce a plausible world.
    /// </summary>
    public TileFlags[] Decode()
    {
        var tiles = new TileFlags[TileCount];
        for (var i = 0; i < tiles.Length; i++)
        {
            var index = ReadIndex(words, IndexBits, i);
            if (index >= palette.Length)
                throw new InvalidDataException(
                    $"chunk record tile {i} indexes palette entry {index} of {palette.Length}.");
            tiles[i] = (TileFlags)palette[index];
        }

        return tiles;
    }

    /// <summary>The narrowest legal width that holds <paramref name="paletteCount"/> entries.</summary>
    public static int IndexBitsFor(int paletteCount) => paletteCount switch
    {
        <= 0 => MinIndexBits,
        <= 1 << MinIndexBits => MinIndexBits,
        <= 1 << 8 => 8,
        <= MaxPaletteEntries => MaxIndexBits,
        _ => throw new ArgumentOutOfRangeException(
            nameof(paletteCount), paletteCount, $"a palette holds at most {MaxPaletteEntries} entries.")
    };

    /// <summary>Words needed to pack <paramref name="tileCount"/> indices at <paramref name="bits"/> bits.</summary>
    public static int WordCount(int tileCount, int bits) => (int)(((long)tileCount * bits + 63) / 64);

    private static void WriteIndex(ulong[] words, int bits, int index, int value)
    {
        var bitPosition = (long)index * bits;
        var word = (int)(bitPosition >> 6);
        var offset = (int)(bitPosition & 63);
        var pattern = (ulong)(uint)value;

        words[word] |= pattern << offset;
        if (offset + bits > 64)
            words[word + 1] |= pattern >> (64 - offset);
    }

    private static int ReadIndex(ReadOnlySpan<ulong> words, int bits, int index)
    {
        var bitPosition = (long)index * bits;
        var word = (int)(bitPosition >> 6);
        var offset = (int)(bitPosition & 63);
        var mask = (1UL << bits) - 1;

        var packed = words[word] >> offset;
        if (offset + bits > 64)
            packed |= words[word + 1] << (64 - offset);

        return (int)(packed & mask);
    }

    private static byte[] Serialise(int width, int height, int bits, byte[] palette, ulong[] words)
    {
        var bytes = new byte[HeaderBytes + palette.Length + words.Length * sizeof(ulong)];
        bytes[0] = RecordVersion;
        bytes[1] = (byte)width;
        bytes[2] = (byte)height;
        bytes[3] = (byte)bits;
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(4, 2), (ushort)palette.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(bytes.AsSpan(6, 2), (ushort)words.Length);
        palette.CopyTo(bytes, HeaderBytes);
        var at = HeaderBytes + palette.Length;
        for (var i = 0; i < words.Length; i++)
        {
            BinaryPrimitives.WriteUInt64LittleEndian(bytes.AsSpan(at, sizeof(ulong)), words[i]);
            at += sizeof(ulong);
        }

        return bytes;
    }

    /// <summary>Diagnostic summary: extent, width, palette and encoded size.</summary>
    public override string ToString()
    {
        var sb = new StringBuilder();
        sb.Append($"{Width}x{Height} chunk, {PaletteCount} palette entries at {IndexBits} bits, {bytes.Length} B");
        return sb.ToString();
    }
}
