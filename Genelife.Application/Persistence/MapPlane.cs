namespace Genelife.Api.Persistence;

/// <summary>
/// A world's <b>identity</b>: what makes a stored tile plane <i>this</i> world's plane and not another's
/// (P1, <c>docs/plans/event-sourced-world-state.md</c> §3.2 and §5).
///
/// <para>
/// The three values are the ones a save already carries on <see cref="PersistedMap"/> and the ones the
/// generator already owns: the canonical spec hash (<c>MapGenerator.ComputeSignature</c>), the generator
/// version (<c>MapGenerator.GeneratorVersion</c>) and the ordered pass manifest
/// (<c>MapGenerator.ComputePassManifest</c>). The spec hash alone is <b>not</b> the identity — it is
/// computed from the spec fields only, so a build that bumped its generator version produces a different
/// world for the same spec hash. That is exactly the case the identity check exists for.
/// </para>
/// </summary>
public sealed record MapPlaneIdentity(string SpecHash, int GeneratorVersion, string PassManifest)
{
    /// <summary>The identity, written the way the refusals name it.</summary>
    public string Describe() =>
        $"specHash {SpecHash}, generator version {GeneratorVersion}, pass manifest '{PassManifest}'";
}

/// <summary>
/// The save's <b>pointer</b> to its stored plane (P1): the plane's identity, the encoding version, the
/// dimensions the plane must decode to, and the SHA-256 of the payload it must hash to.
///
/// <para>
/// This is what a snapshot row carries — <b>not</b> the bytes. A plane is ~10–20 MB of runs; a capture
/// lands every ~600 ticks, so a snapshot that carried the payload would put the plane back on the
/// per-capture write path this phase exists to remove. The snapshot stays the size it is today and the
/// plane is written once per world identity (and again only when the ground changes).
/// </para>
/// </summary>
public sealed class MapPlaneReference
{
    /// <summary>Parameterless for the save's JSON payload; nothing constructs one without values.</summary>
    public MapPlaneReference()
    {
    }

    public MapPlaneReference(
        string specHash,
        int generatorVersion,
        string passManifest,
        int encodingVersion,
        int width,
        int height,
        int chunkSize,
        string digest)
    {
        SpecHash = specHash;
        GeneratorVersion = generatorVersion;
        PassManifest = passManifest;
        EncodingVersion = encodingVersion;
        Width = width;
        Height = height;
        ChunkSize = chunkSize;
        Digest = digest;
    }

    /// <summary>The canonical spec hash — the plane table's lookup key.</summary>
    public string SpecHash { get; set; } = string.Empty;

    /// <summary>The generator that made the plane (<c>MapGenerator.GeneratorVersion</c>).</summary>
    public int GeneratorVersion { get; set; }

    /// <summary>The ordered pass manifest that made it (<c>MapGenerator.ComputePassManifest</c>).</summary>
    public string PassManifest { get; set; } = string.Empty;

    /// <summary>Version of the plane payload's encoding (<see cref="MapPlaneCodec.CurrentEncodingVersion"/>).</summary>
    public int EncodingVersion { get; set; }

    /// <summary>The extent the payload must decode to, in tiles.</summary>
    public int Width { get; set; }
    public int Height { get; set; }

    /// <summary>Tiles per chunk the payload was cut in — <c>MapChunkProtocol.ChunkSize</c>.</summary>
    public int ChunkSize { get; set; }

    /// <summary>SHA-256 (hex) over the stored payload.</summary>
    public string Digest { get; set; } = string.Empty;

    public MapPlaneIdentity Identity => new(SpecHash, GeneratorVersion, PassManifest);

    /// <summary>The pointer's own dimensions, as a refusal names them.</summary>
    public string DescribeDimensions() => $"{Width}x{Height} in {ChunkSize}-tile chunks";
}

/// <summary>
/// One row of the <c>map_planes</c> table: a world identity, the encoding version, the dimensions, the
/// digest and the encoded plane itself.
///
/// <para>One row per <b>world identity</b> — never one per capture. The row is re-written in place when
/// the ground changes (an accepted <c>POST /api/map/edits</c> commit, or a chunk-store bake), which is
/// why <see cref="CreatedAt"/> is the row's "as of" stamp rather than its first write.
/// </para>
/// </summary>
public sealed record MapPlaneRecord(
    string SpecHash,
    int GeneratorVersion,
    string PassManifest,
    int EncodingVersion,
    int Width,
    int Height,
    int ChunkSize,
    string Digest,
    byte[] Payload,
    DateTimeOffset CreatedAt)
{
    public MapPlaneIdentity Identity => new(SpecHash, GeneratorVersion, PassManifest);

    /// <summary>The pointer a snapshot row carries for this plane — no payload, no bytes.</summary>
    public MapPlaneReference ToReference() => new(
        SpecHash,
        GeneratorVersion,
        PassManifest,
        EncodingVersion,
        Width,
        Height,
        ChunkSize,
        Digest);
}
