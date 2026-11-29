using System.Numerics;
using Arch.Core;
using Genelife.Components.Employment;
using Genelife.Components.Gen;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Map;
using Genelife.Economy;

namespace Genelife.Family;

public sealed record CandidateGenerationResult(
    IReadOnlyList<Entity> Candidates,
    IReadOnlyList<RejectedCandidate> Rejections,
    int Inspected);

/// <summary>
/// Local candidate generation from household, workplace, school and spatial
/// neighbours. It never scans the full population per genos.
/// </summary>
/// <remarks>
/// The result is the <see cref="RelationshipOptions.MaxCandidatesPerGenos"/>
/// eligible candidates with the smallest (NetworkId, Id) key, and candidate keys
/// are unique. That lets the generator select the result in ONE bounded pass
/// instead of materialising the whole union, filtering it and sorting it: once
/// the cap is filled, a candidate with a larger key can never enter the result, so
/// its eligibility is not evaluated and it is not retained.
/// <para>
/// When <paramref name="pool"/> is supplied the caller has already projected every
/// genos onto the pair-independent half of the eligibility rules
/// (<see cref="PairingPoolEntry"/>). The generator then drops, without any pair
/// work, every candidate that fails its own half, every candidate outside the age
/// gap, and every same-sex candidate when same-sex pairing is disabled. The genos
/// passed in must therefore have <see cref="Alive"/> and <see cref="Traits"/>,
/// which is what the exposure system's query already guarantees.
/// </para>
/// The selected candidate list is identical to the previous "build the full
/// union, filter, sort, truncate" form; only the diagnostic rejection list is
/// limited to the candidates actually evaluated, and the result carries the
/// number of candidates evaluated rather than the size of the raw union.
/// </remarks>
public sealed class CandidateGenerator
{
    private readonly World world;
    private readonly EconomyContext economy;
    private readonly RelationshipIndex relationships;
    private readonly RelationshipOptions options;
    private readonly Func<Entity, Vector2> positionOf;

    // Scratch state reused across calls. This runs once a month for the life of
    // the world, so re-allocating a per-genos result set and dedupe set was a
    // standing source of gen0/1 churn.
    private readonly List<(Entity Entity, ulong NetworkId)> best = new();
    private readonly HashSet<Entity> seen = new();

    public CandidateGenerator(
        World world,
        EconomyContext economy,
        RelationshipIndex relationships,
        RelationshipOptions options)
    {
        this.world = world;
        this.economy = economy;
        this.relationships = relationships;
        this.options = options;
        positionOf = GetPosition;
    }

    public CandidateGenerationResult Generate(
        Entity genos,
        SpatialIndex spatial,
        IReadOnlyDictionary<Entity, List<Entity>> studentsBySchool,
        RelationshipCache? cache = null,
        long tick = 0,
        IReadOnlyDictionary<Entity, PairingPoolEntry>? pool = null,
        bool collectRejections = true)
    {
        var cap = options.MaxCandidatesPerGenos;
        best.Clear();
        seen.Clear();
        var rejections = collectRejections ? new List<RejectedCandidate>() : null;
        var cooldown = cache is null
            ? (Func<Entity, Entity, bool>)((_, _) => false)
            : (first, second) => cache.InCooldown(first, second, tick);

        var hasAge = world.Has<Alive>(genos);
        var genosAge = hasAge ? world.Get<Alive>(genos).Age : 0;
        var minCandidateAge = genosAge - options.MaxAgeGap;
        var maxCandidateAge = genosAge + options.MaxAgeGap;
        var hasTraits = world.Has<Traits>(genos);
        var genosSex = hasTraits ? world.Get<Traits>(genos).Sex : Sex.Male;

        void Consider(Entity candidate)
        {
            if (candidate == genos)
                return;

            ulong networkId;
            if (pool is not null)
            {
                // Absent from the pool => fails its own eligibility half => rejected
                // for every genos, so it never needs a pair evaluation.
                if (!pool.TryGetValue(candidate, out var entry))
                    return;

                // Pair-independent hard rejections, applied before any world access
                // or pair evaluation. Both mirror EligibilityPolicy's own rules.
                if (hasAge && (entry.Age < minCandidateAge || entry.Age > maxCandidateAge))
                    return;
                if (hasTraits && !options.AllowSameSexPairing && entry.Sex == genosSex)
                    return;

                networkId = entry.NetworkId;
            }
            else
            {
                networkId = NetworkIdOf(candidate);
            }

            // `best` is held sorted ascending by (NetworkId, Id), so its last
            // entry is the worst survivor. A candidate with a strictly larger key
            // cannot displace it and is dropped before any eligibility work.
            if (best.Count == cap)
            {
                var worst = best[cap - 1];
                if (networkId > worst.NetworkId ||
                    (networkId == worst.NetworkId && candidate.Id > worst.Entity.Id))
                    return;
            }

            if (!seen.Add(candidate))
                return;

            var eligibility = EligibilityPolicy.Evaluate(
                world,
                relationships,
                genos,
                candidate,
                options,
                cooldown);

            if (!eligibility.Eligible)
            {
                rejections?.Add(new RejectedCandidate(candidate, eligibility.Code ?? "ineligible"));
                return;
            }

            var index = best.Count;
            for (var i = 0; i < best.Count; i++)
            {
                var entry = best[i];
                if (entry.NetworkId > networkId ||
                    (entry.NetworkId == networkId && entry.Entity.Id > candidate.Id))
                {
                    index = i;
                    break;
                }
            }

            best.Insert(index, (candidate, networkId));
            if (best.Count > cap)
                best.RemoveAt(cap);
        }

        if (economy.Housing.HouseholdByGenos.TryGetValue(genos, out var household))
        {
            foreach (var member in economy.Housing.GetMembers(household))
                Consider(member);
        }

        if (world.Has<Employee>(genos))
        {
            var company = world.Get<Employee>(genos).Company;
            if (economy.Employment.EmployeesByCompany.TryGetValue(company, out var employees))
            {
                foreach (var employee in employees)
                    Consider(employee);
            }
        }

        if (world.Has<Enrollment>(genos))
        {
            var school = world.Get<Enrollment>(genos).School;
            if (studentsBySchool.TryGetValue(school, out var students))
            {
                foreach (var student in students)
                    Consider(student);
            }
        }

        if (world.Has<Location>(genos))
            ConsiderNeighbourhood(genos, world.Get<Location>(genos).Position, spatial, pool, Consider);

        var candidates = new List<Entity>(best.Count);
        foreach (var entry in best)
            candidates.Add(entry.Entity);

        return new CandidateGenerationResult(
            candidates,
            rejections ?? (IReadOnlyList<RejectedCandidate>)Array.Empty<RejectedCandidate>(),
            seen.Count);
    }

    /// <summary>
    /// Feeds the spatial half of the candidate union into <paramref name="consider"/>.
    /// The set is "located entities within the radius, intersected with the eligible
    /// pool", and it is symmetric: it can be produced by walking the index cells in
    /// range, or by walking the pool and distance-testing each member. Both produce
    /// the same set, so the cheaper side is walked — the pool wins when the AOI is
    /// denser than the pool (a co-located population), the cells win when it is
    /// sparser. Nothing about the result depends on which side is walked.
    /// </summary>
    private void ConsiderNeighbourhood(
        Entity genos,
        Vector2 position,
        SpatialIndex spatial,
        IReadOnlyDictionary<Entity, PairingPoolEntry>? pool,
        Action<Entity> consider)
    {
        var radius = options.NeighbourRadiusTiles;

        // Walk the cheaper side. The comparison must be pool-vs-AOI, not pool-vs-world:
        // the pool is a subset of the world, so `pool.Count <= spatial.EntityCount` is
        // always true and would silently turn this local query into one full pool scan
        // per genos (O(n^2) for the monthly pass). CountInRadius is the real AOI size.
        if (pool is not null && pool.Count <= spatial.CountInRadius(position, radius))
        {
            float radiusSq = radius * radius;
            foreach (var (candidate, entry) in pool)
            {
                if (candidate == genos || !entry.HasLocation)
                    continue;
                if (Vector2.DistanceSquared(position, entry.Position) <= radiusSq)
                    consider(candidate);
            }
            return;
        }

        spatial.CollectNeighbors(position, radius, positionOf, consider);
    }

    private Vector2 GetPosition(Entity entity) =>
        world.IsAlive(entity) && world.Has<Location>(entity)
            ? world.Get<Location>(entity).Position
            : Vector2.Zero;

    private ulong NetworkIdOf(Entity entity) =>
        world.Has<NetworkId>(entity) ? world.Get<NetworkId>(entity).Value : (ulong)entity.Id;
}
