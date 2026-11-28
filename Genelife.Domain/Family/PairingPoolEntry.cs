using System.Numerics;
using Arch.Core;
using Genelife.Components.Gen;

namespace Genelife.Family;

/// <summary>
/// The per-call projection of one genos onto the half of the pairing eligibility
/// rules that does not depend on the other side of the pair: it must be alive, an
/// adult inside the pairing age window, single, not a dependent, and have traits.
/// A pair can only be eligible when BOTH sides pass their own half, so a candidate
/// absent from this pool is rejected for every genos and never needs a pair
/// evaluation.
/// </summary>
/// <remarks>
/// The entry also carries the candidate's network id, age, sex and position so the
/// generator can apply the pair-independent filters and the spatial test without
/// touching the world per candidate. That matters because a co-located population
/// makes the AOI as large as the population itself.
/// </remarks>
public readonly record struct PairingPoolEntry(
    ulong NetworkId,
    int Age,
    Sex Sex,
    bool HasLocation,
    Vector2 Position);

/// <summary>
/// Builds the <see cref="PairingPoolEntry"/> projection for a whole world pass.
/// Kept next to the entry type so the exposure system and its equivalence tests
/// cannot drift apart on what "pairing-eligible" means.
/// </summary>
public static class PairingPool
{
    public static void Build(
        World world,
        RelationshipIndex relationships,
        RelationshipOptions options,
        IReadOnlyList<Entity> genoses,
        Dictionary<Entity, PairingPoolEntry> into)
    {
        into.Clear();
        foreach (var candidate in genoses)
        {
            if (relationships.HasPartner(candidate))
                continue;
            if (EligibilityPolicy.IsDependent(world, candidate))
                continue;

            var age = world.Get<Alive>(candidate).Age;
            if (age < options.MinimumPairingAge || age > options.MaximumPairingAge)
                continue;

            var hasLocation = world.Has<Location>(candidate);
            into[candidate] = new PairingPoolEntry(
                NetworkIdOf(world, candidate),
                age,
                world.Get<Traits>(candidate).Sex,
                hasLocation,
                hasLocation ? world.Get<Location>(candidate).Position : default);
        }
    }

    public static ulong NetworkIdOf(World world, Entity entity) =>
        world.Has<NetworkId>(entity) ? world.Get<NetworkId>(entity).Value : (ulong)entity.Id;
}
