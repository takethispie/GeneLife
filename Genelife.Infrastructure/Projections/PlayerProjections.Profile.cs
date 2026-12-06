using Genelife.Api.Models;
using Genelife.Messages.Events;
using Marten;
using Marten.Events.Projections;

namespace Genelife.Api.Projections;

/// <summary>
/// The player's <b>profile</b> half of <see cref="PlayerDocument"/> (P1n,
/// <c>docs/plans/event-sourced-world-state.md</c> §5). <c>PersistedPlayerProfile</c> was a second row per player keyed
/// by the player id, which is exactly what <see cref="PlayerDocument.Id"/> already is, so the profile folds onto the
/// same document rather than into a second one — the argument P1f made for the social settings and the edges.
///
/// <para>
/// <b>Which fact states which column.</b> <c>player_profile_created</c> states the creation tick (it always carried the
/// genos and the tick and the profile's <c>CreatedTick</c> was never folded). <c>player_command_applied</c> states the
/// last action tick: it is emitted for every admitted player action with that action's tick, which is the only thing
/// that moves <c>PlayerProfile.LastActionTick</c>. <c>genos_died</c> states the last life's name, age, household and
/// death tick — the same four values <c>PlayerLifecycleSystem.CaptureDeath</c> and the engine's event hook copy onto the
/// profile, and the only facts that name them. <c>player_respawn_child_created</c> states the pending respawn pointer,
/// which nothing else can (`child_born` and `birth_recorded` describe the child's parents, not the player's pointer).
/// </para>
///
/// <para>
/// <b><c>LastGenosTraits</c> is not folded here.</b> It is the dead genos's own trait payload, which its
/// <see cref="GenosDocument"/> already carries, so a second copy on the player would be two answers to one question —
/// the loader derives it from that document (a <c>Derived</c> carrier in the coverage table).
/// <c>LastSequence</c> is folded from nothing because nothing writes it (see the column's note).
/// </para>
/// </summary>
public sealed partial class PlayerProjection
{
    public async Task Project(GenosDied e, IDocumentOperations ops)
    {
        var document = await LoadForGenos(ops, e.GenosNetworkId);
        if (document is null)
            return;

        document.LastGenosName ??= e.Name;
        if (document.LastGenosAge == 0)
            document.LastGenosAge = e.Age;
        if (document.LastGenosHouseholdNetworkId == 0)
            document.LastGenosHouseholdNetworkId = e.HouseholdNetworkId;
        if (document.LastGenosDeathTick == 0)
            document.LastGenosDeathTick = e.Tick;

        document.UpdatedTick = e.Tick;
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }

    public async Task Project(PlayerRespawnChildCreated e, IDocumentOperations ops)
    {
        if (string.IsNullOrEmpty(e.PlayerId))
            return;

        var document = await GetOrCreate(ops, e.PlayerId);
        document.PendingRespawnGenosNetworkId = e.ChildNetworkId;
        document.UpdatedTick = e.Tick;
        document.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(document);
    }

    /// <summary>
    /// The player whose current (or last) life is this genos. The profile is keyed by the player, not the genos, so a
    /// genos's death has to find its player — the same lookup <c>PlayerIdForGenos</c> does for employment facts.
    /// A genos no player controls finds nothing and folds nothing.
    /// </summary>
    private static async Task<PlayerDocument?> LoadForGenos(IDocumentOperations ops, ulong genosNetworkId)
    {
        if (genosNetworkId == 0)
            return null;

        var players = await ops.Query<PlayerDocument>()
            .Where(document => document.GenosNetworkId == genosNetworkId)
            .ToListAsync();

        return players.Count > 0 ? players[^1] : null;
    }
}
