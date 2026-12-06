using System.Security.Cryptography;
using System.Text;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Map;

namespace Genelife.Api.Persistence;

/// <summary>
/// The one translation between the live tile plane and its stored form (P1,
/// <c>docs/plans/event-sourced-world-state.md</c> §3.2 and §5). A boot on a world with a stored plane
/// <b>decodes</b> it into the dense array instead of running the generator again: generation is 265.5 s
/// of a 3 m 59 s boot, and the plane it produces is already the live base <see cref="TileGrid"/> indexes.
///
/// <para>
/// <b>Encode</b> (<see cref="Encode"/>): per chunk, the run list the chunk wire protocol already ships
/// — the very <see cref="SimulationEngine.BuildMapTileRuns"/> the client's chunks are built with, in
/// chunk-local coordinates — concatenated in chunk order (row-major over the chunk grid), under a header
/// that restates the plane's own dimensions. There is no second tile format: a run is
/// <c>{ X, Y, Length, Flags }</c> with the same meaning it has on the wire
/// (<see cref="MapChunkProtocol"/>), and the only thing this file adds is a container.
/// </para>
///
/// <para>
/// <b>Decode</b> (<see cref="Resolve"/>) verifies before it writes a single tile: the plane row is
/// resolved by identity, its payload is digested, its header is checked against the save's extent, and
/// only then are the runs expanded into the dense array. Every failure is a
/// <see cref="MapPlaneRefusedException"/> naming the check — never a repair.
/// </para>
///
/// <para>
/// <b>Format</b> (all integers little-endian, part of the payload so one digest covers everything):
/// <code>
/// header : magic "GLPL" (4 B) | encoding version (1 B) | reserved 0 (3 B)
///          | width (i32) | height (i32) | chunk size (i32)
///          | minX (i32) | minY (i32) | chunks per side X (i32) | chunks per side Y (i32)
/// chunk  : run count (u16), then that many runs, row-major over the chunk grid
/// run    : x (u16) | y (u16) | length (u16) | flags (u8)
/// </code>
/// The run fields are the wire's own values, narrowed because a run inside a chunk can only address a
/// chunk-local tile (<c>0 .. ChunkSize-1</c>) and a length of at most <c>ChunkSize</c> — the chunk-local
/// rule the protocol already states. <b>Narrowing the container does not change what a run means</b>, and
/// the wire, its <see cref="MapChunkProtocol.TileEncodingVersion"/> and its bytes are untouched by
/// this file.
/// </para>
///
/// <para>
/// <b>Size.</b> The earlier estimate for the whole 16 000² plane was ~10–20 MB of binary runs against
/// 191 845 727 B for the same plane as JSON. The real encoded size is measured on a live world by the
/// operator, not asserted here.
/// </para>
/// </summary>
public static class MapPlaneCodec
{
    /// <summary>
    /// Version of the <b>plane payload</b> encoding. Its own field on purpose: it moves independently of
    /// the snapshot schema (<see cref="PersistedWorldState.CurrentSchemaVersion"/>) and of the chunk wire
    /// protocol's <see cref="MapChunkProtocol.TileEncodingVersion"/>. Bump it when the container
    /// changes; a build that meets a version it does not know refuses the save rather than mis-decoding
    /// the world's terrain.
    /// </summary>
    public const int CurrentEncodingVersion = 1;

    private const int HeaderBytes = 4 + 1 + 3 + (7 * 4);
    private const int RunBytes = sizeof(ushort) + sizeof(ushort) + sizeof(ushort) + sizeof(byte);
    private const int ChunkCountBytes = sizeof(ushort);

    private static ReadOnlySpan<byte> Magic => "GLPL"u8;

    /// <summary>
    /// Encodes the live plane of <paramref name="generated"/> as one stored plane record: the world's
    /// identity, the encoding version, the plane's own dimensions, the SHA-256 of the payload, and the
    /// payload itself.
    ///
    /// <para>
    /// The tiles are read through <see cref="SimulationEngine.BuildMapTileRuns"/> chunk by chunk, so the
    /// runs are byte-for-byte the ones <c>GET /api/map/chunks</c> would produce for the same chunk and
    /// spec hash — a plane is the world's own chunks, concatenated, not a parallel encoding of them.
    /// </para>
    /// </summary>
    public static MapPlaneRecord Encode(GeneratedMap generated)
    {
        ArgumentNullException.ThrowIfNull(generated);

        var options = generated.Options;
        var bounds = options.Bounds;
        var chunkSize = MapChunkProtocol.ChunkSize;
        var chunksX = MapChunkProtocol.ChunksPerSide(options.Width);
        var chunksY = MapChunkProtocol.ChunksPerSide(options.Height);

        using var buffer = new MemoryStream(capacity: 1 << 22);
        using (var writer = new BinaryWriter(buffer, Encoding.UTF8, leaveOpen: true))
        {
            writer.Write(Magic);
            writer.Write((byte)CurrentEncodingVersion);
            writer.Write(new byte[3]);
            writer.Write(options.Width);
            writer.Write(options.Height);
            writer.Write(chunkSize);
            writer.Write(bounds.MinX);
            writer.Write(bounds.MinY);
            writer.Write(chunksX);
            writer.Write(chunksY);

            // The flags name → byte table: a world only ever carries a handful of distinct run values, and
            // the wire expresses them as the enum's own names (BuildMapTileRuns writes ToString()). Parsing
            // each distinct name once keeps the encode a linear walk of the plane.
            var flagBytes = new Dictionary<string, byte>(StringComparer.Ordinal);

            for (var cy = 0; cy < chunksY; cy++)
            {
                for (var cx = 0; cx < chunksX; cx++)
                {
                    var (minX, minY, maxX, maxY) = MapChunkProtocol.ChunkTileBounds(
                        cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);

                    var runs = SimulationEngine.BuildMapTileRuns(
                        generated,
                        new MapBounds(minX, minY, maxX, maxY),
                        minX,
                        minY);

                    writer.Write((ushort)runs.Count);
                    foreach (var run in runs)
                    {
                        if (!flagBytes.TryGetValue(run.Flags, out var flag))
                            flagBytes[run.Flags] = flag = (byte)Enum.Parse<TileFlags>(run.Flags);

                        writer.Write((ushort)run.X);
                        writer.Write((ushort)run.Y);
                        writer.Write((ushort)run.Length);
                        writer.Write(flag);
                    }
                }
            }
        }

        var payload = buffer.ToArray();

        return new MapPlaneRecord(
            generated.CanonicalSignature,
            MapGenerator.GeneratorVersion,
            MapGenerator.ComputePassManifest(),
            CurrentEncodingVersion,
            options.Width,
            options.Height,
            chunkSize,
            Digest(payload),
            payload,
            DateTimeOffset.UtcNow);
    }

    /// <summary>
    /// Resolves the plane a save points at and decodes it into the dense tile plane — verifying
    /// <b>identity</b>, then the <b>digest</b>, then the <b>dimensions</b> before a tile is written.
    ///
    /// <para>
    /// The order is deliberate: the row is first proven to be <i>this world's</i> plane, so a digest
    /// message never describes another world's payload; then the payload is proven intact, so a decode
    /// never expands corrupt runs; then its extent is proven to be the save's, so a truncated array is
    /// never handed to the loader.
    /// </para>
    /// </summary>
    /// <exception cref="MapPlaneRefusedException">A check failed; the message names it and states the action.</exception>
    public static TileFlags[] Resolve(PersistedMap map, IMapPlaneStore store)
    {
        ArgumentNullException.ThrowIfNull(map);
        ArgumentNullException.ThrowIfNull(store);

        var reference = map.Plane ?? throw MapPlaneRefusedException.MissingPointer(map.CanonicalSignature);

        // The pointer must describe THIS save's world: a pointer carried over from another extent (a save
        // spliced together, or a world resized) decodes into an array of the wrong length, so it is refused
        // here rather than at the first tile read.
        if (reference.Width != map.Width || reference.Height != map.Height)
        {
            throw MapPlaneRefusedException.WrongDimensions(
                new MapPlaneReference(
                    reference.SpecHash,
                    reference.GeneratorVersion,
                    reference.PassManifest,
                    reference.EncodingVersion,
                    map.Width,
                    map.Height,
                    reference.ChunkSize,
                    reference.Digest),
                reference.DescribeDimensions());
        }

        var rows = store.Load(reference.SpecHash);
        if (rows.Count == 0)
            throw MapPlaneRefusedException.Missing(reference);

        var record = rows.FirstOrDefault(row => row.Identity == reference.Identity);
        if (record is null)
        {
            throw MapPlaneRefusedException.WrongIdentity(
                reference,
                rows.Select(row => row.Identity).Distinct().ToList());
        }

        var digest = Digest(record.Payload);
        if (!string.Equals(digest, reference.Digest, StringComparison.OrdinalIgnoreCase))
            throw MapPlaneRefusedException.BadDigest(reference, digest);

        return Decode(record, reference);
    }

    /// <summary>SHA-256 over the payload, hex (uppercase) — the one digest a plane record carries.</summary>
    public static string Digest(ReadOnlySpan<byte> payload) =>
        Convert.ToHexString(SHA256.HashData(payload));

    /// <summary>
    /// Expands a verified payload into the dense, row-major plane the world reads by index. Throws a
    /// <see cref="MapPlaneRefusedException"/> when the header does not describe the save's world or a run
    /// leaves its chunk — a plane is never partially applied.
    /// </summary>
    private static TileFlags[] Decode(MapPlaneRecord record, MapPlaneReference reference)
    {
        var payload = record.Payload;
        if (payload.Length < HeaderBytes)
            throw MapPlaneRefusedException.WrongDimensions(reference, $"{payload.Length} bytes (no header)");

        using var reader = new BinaryReader(new MemoryStream(payload, writable: false), Encoding.UTF8);

        var magic = reader.ReadBytes(4);
        if (!magic.AsSpan().SequenceEqual(Magic))
            throw MapPlaneRefusedException.WrongDimensions(reference, "a payload that is not a plane (no GLPL header)");

        var encodingVersion = reader.ReadByte();
        if (encodingVersion != CurrentEncodingVersion)
            throw MapPlaneRefusedException.UnknownEncoding(encodingVersion, CurrentEncodingVersion);

        reader.ReadBytes(3); // reserved

        var width = reader.ReadInt32();
        var height = reader.ReadInt32();
        var chunkSize = reader.ReadInt32();
        var minX = reader.ReadInt32();
        var minY = reader.ReadInt32();
        var chunksX = reader.ReadInt32();
        var chunksY = reader.ReadInt32();

        var expectedBounds = new MapOptions { Width = reference.Width, Height = reference.Height }.Bounds;
        var expectedChunksX = MapChunkProtocol.ChunksPerSide(reference.Width);
        var expectedChunksY = MapChunkProtocol.ChunksPerSide(reference.Height);
        var expectedChunkSize = reference.ChunkSize;

        if (width != reference.Width
            || height != reference.Height
            || chunkSize != expectedChunkSize
            || minX != expectedBounds.MinX
            || minY != expectedBounds.MinY
            || chunksX != expectedChunksX
            || chunksY != expectedChunksY)
        {
            throw MapPlaneRefusedException.WrongDimensions(
                reference,
                $"{width}x{height} in {chunkSize}-tile chunks at ({minX},{minY}), {chunksX}x{chunksY} chunks");
        }

        var bounds = new MapBounds(minX, minY, minX + width - 1, minY + height - 1);
        var plane = new TileFlags[checked(width * height)];

        for (var cy = 0; cy < chunksY; cy++)
        {
            for (var cx = 0; cx < chunksX; cx++)
            {
                var (chunkMinX, chunkMinY, chunkMaxX, chunkMaxY) = MapChunkProtocol.ChunkTileBounds(
                    cx, cy, bounds.MinX, bounds.MinY, bounds.MaxX, bounds.MaxY);
                var chunkWidth = chunkMaxX - chunkMinX + 1;
                var chunkHeight = chunkMaxY - chunkMinY + 1;

                if (reader.BaseStream.Length - reader.BaseStream.Position < ChunkCountBytes)
                    throw MapPlaneRefusedException.WrongDimensions(reference, "a payload truncated inside its chunk grid");

                var runCount = reader.ReadUInt16();
                if (runCount > chunkWidth * chunkHeight)
                {
                    throw MapPlaneRefusedException.WrongDimensions(
                        reference,
                        $"{runCount} runs in chunk ({cx},{cy}), which holds {chunkWidth * chunkHeight} tiles");
                }

                for (var run = 0; run < runCount; run++)
                {
                    if (reader.BaseStream.Length - reader.BaseStream.Position < RunBytes)
                        throw MapPlaneRefusedException.WrongDimensions(reference, "a payload truncated inside a run");

                    int x = reader.ReadUInt16();
                    int y = reader.ReadUInt16();
                    int length = reader.ReadUInt16();
                    var flags = (TileFlags)reader.ReadByte();

                    if (length <= 0 || x + length > chunkWidth || y >= chunkHeight)
                    {
                        throw MapPlaneRefusedException.WrongDimensions(
                            reference,
                            $"a run x={x} y={y} length={length} that leaves chunk ({cx},{cy}) " +
                            $"({chunkWidth}x{chunkHeight} tiles)");
                    }

                    var rowStart = IndexOf(chunkMinX + x, chunkMinY + y, bounds);
                    for (var offset = 0; offset < length; offset++)
                        plane[rowStart + offset] = flags;
                }
            }
        }

        return plane;
    }

    /// <summary>The row-major index of a world tile in the plane — the same order <see cref="TileGrid"/> reads.</summary>
    private static int IndexOf(int tileX, int tileY, MapBounds bounds) =>
        ((tileY - bounds.MinY) * bounds.Width) + (tileX - bounds.MinX);
}
