namespace Genelife.Api.DTOs;

/// <summary>
/// The body of <c>POST /api/map/edits</c> — one <b>terrain mutation command</b>
/// (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P3).
///
/// <para>
/// <b>A rectangle and a ground cover, nothing else.</b> There is no water level and no elevation field,
/// because terraforming is <b>ground covers only</b> (PO ruling 2026-12-03): water and elevation are
/// world-owned, and a request that asks for them is refused rather than silently ignored. There is also
/// no command id and no async shape — a synchronous 200 is the whole contract at this size (the
/// <c>202 Accepted + /api/commands/{id}</c> form is V7-T2's, and does not exist in this codebase yet).
/// </para>
/// </summary>
public sealed class MapEditRequest
{
    /// <summary>Inclusive world-tile rectangle to paint.</summary>
    public int MinX { get; set; }
    public int MinY { get; set; }
    public int MaxX { get; set; }
    public int MaxY { get; set; }

    /// <summary>
    /// The ground cover to paint, by name — the closed vocabulary is
    /// <c>soil</c> (bare land), <c>pave</c> (a road surface over land), <c>water</c>, <c>none</c>,
    /// <c>occupied</c>, <c>reserved</c>.
    ///
    /// <para>Only <c>soil</c> and <c>pave</c> are accepted; the other four exist so a caller can be
    /// <b>refused by name</b> (the water refusal is the PO ruling's control). An unrecognised name is
    /// refused as <c>unknown-value</c>.</para>
    /// </summary>
    public string? Value { get; set; }
}

/// <summary>
/// The answer to <c>POST /api/map/edits</c> — the same four fields the command layer returns
/// (<c>{ accepted, editRevision, tilesChanged, chunksTouched }</c>), plus the structured refusal when
/// <see cref="Accepted"/> is false.
///
/// <para>
/// <b>A refusal is total:</b> nothing was appended, so <see cref="EditRevision"/> is the world's
/// unchanged revision and <see cref="TilesChanged"/>/<see cref="ChunksTouched"/> are 0. There is no
/// partial edit to clean up.
/// </para>
/// </summary>
public sealed class MapEditResponse
{
    /// <summary>True when the command was applied; false when it was refused.</summary>
    public bool Accepted { get; set; }

    /// <summary>
    /// The world's edit revision <b>after</b> the command — feed it back as <c>since</c> to
    /// <c>GET /api/map/chunks/versions</c> to see exactly the chunks this command touched.
    /// </summary>
    public int EditRevision { get; set; }

    /// <summary>Tiles whose value actually changed. A repaint of a value already in place changes 0.</summary>
    public int TilesChanged { get; set; }

    /// <summary>Chunks holding at least one changed tile.</summary>
    public int ChunksTouched { get; set; }

    /// <summary>Null when <see cref="Accepted"/>; the refusal otherwise.</summary>
    public MapEditRefusal? Refusal { get; set; }
}

/// <summary>
/// The structured refusal of one command: a stable kebab-case <see cref="Code"/>, a human
/// <see cref="Message"/>, and the offending <see cref="X"/>/<see cref="Y"/> tile or <see cref="Count"/>
/// of tiles.
/// </summary>
public sealed class MapEditRefusal
{
    /// <summary>
    /// One of <c>invalid-rect</c>, <c>out-of-bounds</c>, <c>not-ground-cover</c>, <c>occupied</c>,
    /// <c>area-too-large</c>, <c>unknown-value</c>.
    /// </summary>
    public string Code { get; set; } = string.Empty;

    /// <summary>The sentence shown to the caller; names the offending value or tile.</summary>
    public string Message { get; set; } = string.Empty;

    /// <summary>The offending tile, when the refusal names one.</summary>
    public int? X { get; set; }
    public int? Y { get; set; }

    /// <summary>The offending number of tiles, when the refusal counts them.</summary>
    public int? Count { get; set; }
}
