namespace Genelife.Map.Store.Commands;

/// <summary>
/// Why a <see cref="TerrainEditCommand"/> was refused. A refusal is a <b>value</b>, never an exception:
/// the command layer answers the caller with a code and the offending tile/count, and appends nothing
/// (<c>docs/research/grid-map-mutation.md</c> §8 test 3).
/// </summary>
public enum TerrainEditRefusalCode : byte
{
    /// <summary>Not a refusal — the command was applied.</summary>
    None = 0,

    /// <summary>The rectangle is inverted (<c>MaxX &lt; MinX</c> or <c>MaxY &lt; MinY</c>).</summary>
    InvalidRect = 1,

    /// <summary>The rectangle is not wholly inside the world.</summary>
    OutOfBounds = 2,

    /// <summary>The value is not a ground cover (water / occupied / reserved / empty).</summary>
    NotGroundCover = 3,

    /// <summary>A tile in the rectangle is inside a building footprint.</summary>
    Occupied = 4,

    /// <summary>The rectangle is larger than <see cref="TerrainEditService.MaxTilesPerCommand"/>.</summary>
    AreaTooLarge = 5
}

/// <summary>
/// The structured refusal of one command: a <see cref="Code"/>, a human sentence, and the offending
/// <see cref="Tile"/> (when the refusal names one) or <see cref="Count"/> (when it names a number of
/// tiles) — never an exception to the caller.
/// </summary>
public sealed record TerrainEditRefusal(
    TerrainEditRefusalCode Code,
    string Message,
    TileCoord? Tile = null,
    int? Count = null);

/// <summary>
/// The outcome of one command — the same four fields on the wire and in-process
/// (<c>{ accepted, editRevision, tilesChanged, chunksTouched }</c>), plus the diagnostic
/// <see cref="Chunks"/> list the tests assert on.
///
/// <para>
/// <b>A refusal is total.</b> When <see cref="Accepted"/> is false the journal length, every chunk
/// revision and <see cref="ChunkStore.EditRevision"/> are exactly what they were before the call —
/// there is no partial append to undo, which is the point of validating first.
/// </para>
///
/// <para>
/// <b><see cref="EditRevision"/> is the world's revision after the command</b> (the value to send back
/// as the next <c>since</c> to <c>GET /api/map/chunks/versions</c>), not a per-command counter: the
/// store assigns one monotonic revision per appended delta.
/// </para>
/// </summary>
public sealed record TerrainEditResult
{
    public bool Accepted { get; init; }

    /// <summary>The world's edit revision after the command (unchanged on a refusal).</summary>
    public int EditRevision { get; init; }

    /// <summary>Tiles whose value actually changed — a repaint of the same value appends nothing.</summary>
    public int TilesChanged { get; init; }

    /// <summary>Chunks the command touched (those holding at least one changed tile).</summary>
    public int ChunksTouched { get; init; }

    /// <summary>Null when accepted; the refusal otherwise.</summary>
    public TerrainEditRefusal? Refusal { get; init; }

    /// <summary>Diagnostic: the touched chunks, in the order the command walked them.</summary>
    public IReadOnlyList<ChunkKey> Chunks { get; init; } = Array.Empty<ChunkKey>();

    public static TerrainEditResult Refused(TerrainEditRefusal refusal, int editRevision = 0) =>
        new() { Refusal = refusal, EditRevision = editRevision };

    public override string ToString() => Accepted
        ? $"accepted: {TilesChanged} tiles in {ChunksTouched} chunks, editRevision {EditRevision}"
        : $"refused: {Refusal?.Code} {Refusal?.Message}";
}
