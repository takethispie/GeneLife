namespace Genelife.Api.DTOs;

/// <summary>
/// An operator placing one genos on a tile (GLF-88). <b>Tiles, not world coordinates</b>: the witness
/// needs "put this life far from every open office", which is a statement about tiles, and the map is the
/// tile grid. The fields are named <c>tileX</c>/<c>tileY</c> so a caller cannot mistake them for the
/// world-space <c>x</c>/<c>y</c> that <see cref="GenosStatus"/> publishes.
///
/// <para><b>Admin-only, and never a player verb.</b> The dialect has no teleport; a player walks
/// (<c>WalkToBuilding</c>, GLF-85). This exists because a test or an operator sometimes has to establish a
/// state — e.g. a life far from every office, so <c>SeatSearch.outcome = none_near</c> can be produced at
/// all — and manufacturing it by hand-editing the world is neither reproducible nor visible.</para>
/// </summary>
public sealed class AdminPlaceGenosRequest
{
    public int TileX { get; set; }
    public int TileY { get; set; }
}

/// <summary>
/// The answer to a placement: <b>the tile the genos actually stands on after it</b>, read back from the
/// world rather than echoed from the request. A caller must never be able to believe a move that did not
/// happen — the whole point of answering with the observed position is that a refusal and a move look
/// different without trusting a status code alone.
/// </summary>
public sealed record AdminPlaceGenosStatus(
    ulong GenosNetworkId,
    int TileX,
    int TileY,
    float X,
    float Y);
