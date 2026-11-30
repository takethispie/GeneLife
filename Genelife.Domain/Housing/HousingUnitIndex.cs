using Arch.Core;

namespace Genelife.Housing;

/// <summary>
/// Per-pass snapshot of every housing unit's allocation invariants - the tier,
/// capacity, condition, neighbourhood score, market rent and occupant count a
/// candidate is built from. A monthly housing pass makes one selection attempt
/// per household and each attempt scans the whole vacant set, so gathering these
/// fields from ~10 component/dictionary reads per candidate made the pass
/// O(callers x vacant units) component reads (the month-boundary tick spent
/// ~49 ms of its ~52 ms inside <see cref="HousingAllocator.TrySelectBest"/>).
///
/// Building the invariants once and reusing them turns each candidate into two
/// array reads: candidates are stored in a flat array keyed by entity id, so a
/// lookup is an index plus a version check rather than a hash. The buffer is
/// reused across passes (the owning allocator caches the index), so a steady
/// state pass allocates nothing.
///
/// The indexed fields are stable for the whole pass: housing movement only flips
/// <c>IsVacant</c>/<c>OccupantCount</c> and never mutates tier, capacity,
/// condition, property or the market index, and <c>OccupantCount</c> is carried
/// for completeness but does not participate in the ordering, so the selection
/// is bit-identical to the live-read path.
/// </summary>
public sealed class HousingUnitIndex
{
    private UnitCandidate[] candidates;
    private int[] versions;

    public HousingUnitIndex(int initialCapacity = 4096)
    {
        candidates = new UnitCandidate[initialCapacity];
        versions = new int[initialCapacity];
        Array.Fill(versions, -1);
    }

    /// <summary>Number of entries recorded by the last build.</summary>
    public int Count { get; private set; }

    /// <summary>Drops every entry; the backing buffer is kept for the next build.</summary>
    public void Clear()
    {
        Array.Fill(versions, -1);
        Count = 0;
    }

    internal void Set(Entity unit, in UnitCandidate candidate)
    {
        var id = unit.Id;
        if ((uint)id >= (uint)candidates.Length)
            Grow(id + 1);

        candidates[id] = candidate;
        versions[id] = unit.Version;
        Count++;
    }

    /// <summary>
    /// True when <paramref name="unit"/> was present in the last build (same id
    /// and same version, so a recycled entity id never reads a stale entry).
    /// </summary>
    public bool IsValid(Entity unit)
    {
        var id = unit.Id;
        return (uint)id < (uint)versions.Length && versions[id] == unit.Version;
    }

    /// <summary>The invariants recorded for <paramref name="unit"/>; call only after <see cref="IsValid"/>.</summary>
    public ref readonly UnitCandidate GetRef(Entity unit) => ref candidates[unit.Id];

    private void Grow(int min)
    {
        var size = candidates.Length;
        while (size < min)
            size *= 2;

        var old = versions.Length;
        Array.Resize(ref candidates, size);
        Array.Resize(ref versions, size);
        Array.Fill(versions, -1, old, size - old);
    }
}
