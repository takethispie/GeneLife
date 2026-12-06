namespace Genelife.Messages.Events;

/// <summary>
/// A genos comes into being (P1c, <c>docs/plans/event-sourced-world-state.md</c> §5): identity, age, and —
/// since P1c — the heritable trait set it was created with and the tick. The traits are generated at
/// creation by <c>TraitsGenerator</c>, so this is the only fact that can state them: no later event
/// carries a genos's <c>Sex</c>, <c>Temperament</c>, <c>Aptitude</c>, <c>Morphotype</c>, <c>Handedness</c>,
/// <c>HeightPotential</c>, colour genes or appearance version, and the projection needs them to give
/// <c>GenosDocument</c> the columns the loader reads.
///
/// <para>
/// <b>Append-only shape.</b> <see cref="Traits"/> and <see cref="Tick"/> are optional: events written
/// before P1c carry no traits, and a genos whose creation states none loads with the restore's existing
/// deterministic migration path (<c>TraitsGenerator.Create(seed, networkId, TraitSource.Migration)</c>)
/// instead of a default — a document with <c>TraitsMigrated = false</c> says exactly that.
/// </para>
/// </summary>
public record GenosCreated(
    ulong NetworkId,
    string Name,
    int Age,
    GenosTraits? Traits = null,
    long Tick = 0)
{
    /// <summary>The trait payload, or null when the creation fact predates P1c.</summary>
    public GenosTraits? TraitsOrNull => Traits;
}
