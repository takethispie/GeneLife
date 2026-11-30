using System.IO.Compression;

namespace MeasurePalette;

/// <summary>
/// A minimal RGB8 PNG writer (no dependency): the evidence images the palette card ships must be
/// viewable by a reviewer without installing anything, and a committed harness must not drag an image
/// library into the tree (<c>docs/research/world-generation/README.md</c> §5 rejects ImageSharp's
/// licence). A PNG is a signature, one IHDR, one zlib-compressed IDAT of filtered scanlines and one
/// IEND; CRC32 over each chunk.
/// </summary>
internal static class Png
{
    public static void Write(string path, int width, int height, byte[] rgb)
    {
        if (rgb.Length != width * height * 3)
            throw new ArgumentException("rgb length must be width*height*3");

        using var stream = File.Create(path);
        stream.Write([0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A]);

        Span<byte> header = stackalloc byte[13];
        WriteBigEndian(header[..4], width);
        WriteBigEndian(header.Slice(4, 4), height);
        header[8] = 8;   // bit depth
        header[9] = 2;   // colour type: truecolour RGB
        header[10] = 0;  // compression
        header[11] = 0;  // filter
        header[12] = 0;  // interlace
        Chunk(stream, "IHDR", header);

        var raw = new byte[height * (1 + width * 3)];
        for (var y = 0; y < height; y++)
        {
            raw[y * (1 + width * 3)] = 0; // filter type 0 (None)
            Array.Copy(rgb, y * width * 3, raw, y * (1 + width * 3) + 1, width * 3);
        }

        using var compressed = new MemoryStream();
        using (var zlib = new ZLibStream(compressed, CompressionLevel.Optimal, leaveOpen: true))
            zlib.Write(raw);
        Chunk(stream, "IDAT", compressed.ToArray());

        Chunk(stream, "IEND", ReadOnlySpan<byte>.Empty);
    }

    private static void Chunk(Stream stream, string type, ReadOnlySpan<byte> data)
    {
        Span<byte> length = stackalloc byte[4];
        WriteBigEndian(length, data.Length);
        stream.Write(length);

        var typeBytes = new byte[4];
        for (var i = 0; i < 4; i++)
            typeBytes[i] = (byte)type[i];
        stream.Write(typeBytes);
        stream.Write(data);

        var crc = Crc32(typeBytes, data);
        Span<byte> crcBytes = stackalloc byte[4];
        WriteBigEndian(crcBytes, unchecked((int)crc));
        stream.Write(crcBytes);
    }

    private static void WriteBigEndian(Span<byte> target, int value)
    {
        target[0] = (byte)(value >> 24);
        target[1] = (byte)(value >> 16);
        target[2] = (byte)(value >> 8);
        target[3] = (byte)value;
    }

    private static readonly uint[] Table = BuildTable();

    private static uint[] BuildTable()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            var c = n;
            for (var k = 0; k < 8; k++)
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            table[n] = c;
        }

        return table;
    }

    private static uint Crc32(byte[] type, ReadOnlySpan<byte> data)
    {
        var crc = 0xFFFFFFFFu;
        foreach (var b in type)
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        foreach (var b in data)
            crc = Table[(crc ^ b) & 0xFF] ^ (crc >> 8);
        return crc ^ 0xFFFFFFFFu;
    }
}
