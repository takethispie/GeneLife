using Arch.Core;

namespace Genelife.Components.Housing;

/// <summary>
/// Marks a vacant <see cref="HousingUnit"/> that is HELD for a player arrival (GLF-86).
///
/// <para><b>Why a marker and not a percentage.</b> The seed margin
/// (<see cref="Housing.HousingOptions.SeedVacancyRate"/>, 1.00 %) produced <b>exactly 20</b> spare units on
/// the product world, and every arriving life permanently claimed one — so the margin was a <i>runway</i>
/// that arrival #20 exhausted, not a promise (GLF-92's measurement). The PO's ruling is a <b>reserved
/// pool</b>: N units the simulation's own population never bids for, which only a player life may claim.</para>
///
/// <para><b>What the marker does and does not mean.</b> It is a <i>reservation</i>, not an occupancy: the
/// unit is still <c>IsVacant</c>. The simulation's allocator paths (<c>HousingAllocator.RankVacant</c>,
/// <c>TrySelectBest</c>, <c>TrySelectBestShelter</c> — the shared path for moves, evictions and inflow) skip
/// marked units unless the caller asks for them, and only <c>PlayerOnboarding</c> asks. It is deliberately
/// <b>never removed on assignment</b>: a unit claimed by a player keeps the mark, so when that household
/// ends and the unit falls vacant again it <b>rejoins the pool</b> with no extra bookkeeping, and the
/// claimed unit cannot silently become a simulation home in between.</para>
///
/// <para><b>No structural change mid-iteration.</b> Adding/removing components while a <c>world.Query</c>
/// callback runs is the crash class GLF-67 was bitten by, so the pool is topped up by
/// <see cref="Housing.HousingReserve.TopUp"/> only from callers that are outside a query (world creation
/// and the enrolment grant), never from inside an allocation pass.</para>
/// </summary>
public struct HeldForArrival
{
}
