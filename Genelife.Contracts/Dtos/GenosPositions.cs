namespace Genelife.Api.DTOs;

/// <summary>
/// One agent's draw position: identity plus world coordinates, nothing else.
///
/// <para>
/// This is deliberately the smallest shape that lets a renderer place an agent
/// marker. Identity, household, needs and money stay on <c>GET /api/genoses</c>;
/// the draw path is polled far more often than that resource, so it must not
/// carry it. <see cref="X"/>/<see cref="Y"/> are world-space coordinates in the
/// same space as <see cref="GenosStatus.X"/>/<see cref="GenosStatus.Y"/> (tiles
/// scaled by <c>MapOptions.TileSize</c>, fractional between tiles while moving).
/// </para>
/// </summary>
public sealed class GenosPosition
{
    /// <summary>The agent's stable network id (matches <c>/api/genoses</c>).</summary>
    public ulong NetworkId { get; set; }

    /// <summary>World-space X (see the type remarks).</summary>
    public float X { get; set; }

    /// <summary>World-space Y (see the type remarks).</summary>
    public float Y { get; set; }
}

/// <summary>
/// The answer to <c>GET /api/genoses/positions</c>.
///
/// <para>
/// This is its OWN resource, separate from the map protocol: it has no spec
/// hash, no chunk encoding and no entry in the map manifest, because agents
/// move while the map does not. The one thing it shares with the map is a
/// freshness stamp: <see cref="AsOfTick"/> is the simulation tick the positions
/// were read at, so a client can tell "this is the current tick" from "this is
/// stale" and render the difference rather than a plausible zero (V8 AC-4b).
/// </para>
/// </summary>
public sealed class GenosPositionBatch
{
    /// <summary>
    /// The simulation tick the positions were captured at. The client compares
    /// it against the tick it last saw from the hub's world snapshot to decide
    /// whether the payload is current or stale.
    /// </summary>
    public long AsOfTick { get; set; }

    /// <summary>The agents in the requested rect (or every agent when no rect was given).</summary>
    public List<GenosPosition> Genoses { get; set; } = new();
}
