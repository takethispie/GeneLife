namespace Genelife.Components.Employment;

/// <summary>
/// Marks an <see cref="OpenPosition"/> seat that is HELD for a player arrival (GLF-86) — the seat-side
/// twin of <see cref="Genelife.Components.Housing.HeldForArrival"/>.
///
/// <para><b>The defect it closes, measured not inferred:</b> a life enrolled into the mature default world
/// answered <c>employed=false</c> and <c>seatSearch = {"outcome":"no_openings","postings":130,"openings":0}</c>
/// — 130 adverts, zero seats. The generator sizes seats at <c>workers × (1 − unemployment)</c> and the seed
/// hire (<c>PopulationGenerator.DirectHire</c>) fills every one, so the town's own population had already
/// consumed the whole market before the first player arrived.</para>
///
/// <para><b>Truthfulness is the constraint.</b> The seat is a <i>real</i> <see cref="OpenPosition"/> entity —
/// it is not a hidden capacity number — so <c>openings</c> on <c>/api/player/me</c> counts it, because a
/// player really can be hired into it. What changes is only who may take it: the simulation's own hiring
/// pass (<c>HiringSystem.CollectOpenSeats</c>) skips marked seats, so <c>openings</c> never becomes a lie in
/// the other direction either (it cannot advertise a seat the town's population just took).</para>
///
/// <para><b>Never bought by ignoring capacity.</b> Hiring still goes through the same
/// <c>HiringSystem.TryHire</c> — company fee, solvency and index included. The reserve is a reservation of
/// seats that already exist, not a licence to over-book an office.</para>
/// </summary>
public struct HeldForArrival
{
}
