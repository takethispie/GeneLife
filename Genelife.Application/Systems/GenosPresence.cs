using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Components.Gen;

namespace Genelife.Application.Systems;

/// <summary>
/// The one presence predicate for player-owned genoses.
///
/// A genos is ONLINE only while it is player-controlled AND does not carry the
/// <see cref="Absent"/> marker. An online genos is driven by player intents and is
/// excluded from every AI system; an absent player's genos carries the marker, so
/// it is an NPC for AI purposes and is simultaneously frozen for needs purposes.
///
/// NPC genoses are neither player-controlled nor absent, so they are never
/// "online" and always run the AI — which is why replacing the old
/// <c>WithNone&lt;PlayerControlled&gt;</c> filters with this predicate changes
/// nothing for them. Every system that used to exclude <see cref="PlayerControlled"/>
/// outright asks this instead, so the exclusion is conditional on presence rather
/// than on ownership.
/// </summary>
public static class GenosPresence
{
    public static bool IsOnline(World world, Entity entity) =>
        world.Has<PlayerControlled>(entity) && !world.Has<Absent>(entity);
}
