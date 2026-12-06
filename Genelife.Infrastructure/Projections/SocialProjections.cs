using Genelife.Api.Models;
using Genelife.Messages.Events;
using Marten;
using Marten.Events.Projections;

namespace Genelife.Api.Projections;

/// <summary>
/// The player-keyed social fold (P1f, <c>docs/plans/event-sourced-world-state.md</c> §5), in three parts:
/// the player's own settings and outgoing edges onto <see cref="PlayerDocument"/>, a request onto
/// <see cref="SocialRequestDocument"/>, and a restriction onto <see cref="SocialRestrictionDocument"/>.
///
/// <para>
/// <b>Every handler is an upsert and every collection is a set</b>, so applying the same fact twice does not
/// duplicate an edge — the same shape the family and player projections already use.
/// </para>
///
/// <para>
/// <b>Nothing is invented here.</b> The three settings are after-values off <c>social_settings_changed</c>, a
/// request's status is the status <c>social_request_answered</c> carries, and a restriction is written whole by
/// <c>social_restriction_applied</c>. Expiry is folded by nobody: it is a comparison against the deadline the
/// document already carries, and the loader leaves the graph to make it.
/// </para>
/// </summary>
public sealed partial class PlayerProjection : EventProjection
{
    // ---- P1f: privacy settings ----------------------------------------------------------------------

    public async Task Project(SocialSettingsChanged e, IDocumentOperations ops)
    {
        if (string.IsNullOrEmpty(e.PlayerId))
            return;

        var doc = await GetOrCreate(ops, e.PlayerId);
        doc.ShowDisplayName = e.ShowDisplayName;
        doc.AllowNearbyForNonFriends = e.AllowNearbyForNonFriends;
        doc.FriendsOnlyMessages = e.FriendsOnlyMessages;
        doc.SocialSettingsRecorded = true;
        doc.SocialSettingsTick = e.Tick;
        doc.SocialUpdatedTick = e.Tick;
        doc.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(doc);
    }

    // ---- P1f: the player's outgoing edges -----------------------------------------------------------

    public async Task Project(SocialEdgeFormed e, IDocumentOperations ops)
    {
        if (string.IsNullOrEmpty(e.FromPlayerId) || string.IsNullOrEmpty(e.ToPlayerId))
            return;

        var doc = await GetOrCreate(ops, e.FromPlayerId);
        var existing = doc.SocialEdges.FirstOrDefault(edge =>
            string.Equals(edge.ToPlayerId, e.ToPlayerId, StringComparison.Ordinal)
            && string.Equals(edge.Kind, e.Kind, StringComparison.Ordinal));

        if (existing is null)
        {
            doc.SocialEdges.Add(new SocialEdgeDocument
            {
                ToPlayerId = e.ToPlayerId,
                Kind = e.Kind,
                SinceTick = e.SinceTick,
                Source = e.Source
            });
        }
        else
        {
            // Re-forming the same edge (a second friend request accepted, a block re-applied after a lift)
            // replaces it rather than duplicating it: the key is (from, to, kind) and the fact states the new
            // since tick and source.
            existing.SinceTick = e.SinceTick;
            existing.Source = e.Source;
        }

        doc.SocialUpdatedTick = e.Tick;
        doc.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(doc);
    }

    public async Task Project(SocialEdgeRemoved e, IDocumentOperations ops)
    {
        if (string.IsNullOrEmpty(e.FromPlayerId) || string.IsNullOrEmpty(e.ToPlayerId))
            return;

        var doc = await GetOrCreate(ops, e.FromPlayerId);
        var removed = doc.SocialEdges.RemoveAll(edge =>
            string.Equals(edge.ToPlayerId, e.ToPlayerId, StringComparison.Ordinal)
            && string.Equals(edge.Kind, e.Kind, StringComparison.Ordinal));

        if (removed == 0)
            return;

        doc.SocialUpdatedTick = e.Tick;
        doc.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(doc);
    }
}

/// <summary>
/// A friend request's fold (P1f). Created by <c>social_request_created</c> and moved by
/// <c>social_request_answered</c>; a fact for a request this projection has no document for is skipped, so a
/// fragment of a request cannot resurrect one — the same rule the household fold follows.
/// </summary>
public sealed partial class SocialRequestProjection : EventProjection
{
    public SocialRequestDocument Create(SocialRequestCreated e) => new()
    {
        Id = e.RequestId,
        FromPlayerId = e.FromPlayerId,
        ToPlayerId = e.ToPlayerId,
        Kind = e.Kind,
        Status = "Pending",
        CreatedTick = e.CreatedTick,
        ExpiresTick = e.ExpiresTick,
        UpdatedTick = e.Tick,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    public async Task Project(SocialRequestAnswered e, IDocumentOperations ops)
    {
        if (e.RequestId == Guid.Empty)
            return;

        var doc = await ops.LoadAsync<SocialRequestDocument>(e.RequestId);
        if (doc is null)
            return;

        doc.Status = e.Status;
        doc.UpdatedTick = e.Tick;
        doc.UpdatedAt = DateTimeOffset.UtcNow;
        ops.Store(doc);
    }
}

/// <summary>
/// A moderation restriction's fold (P1f): applied writes the whole restriction, lifted deletes it. Keyed by
/// the moderation action id, which is what a reversal names.
/// </summary>
public sealed partial class SocialRestrictionProjection : EventProjection
{
    public SocialRestrictionDocument Create(SocialRestrictionApplied e) => new()
    {
        Id = e.ActionId,
        PlayerId = e.PlayerId,
        UntilTick = e.UntilTick,
        ChatBlocked = e.ChatBlocked,
        ActivityBlocked = e.ActivityBlocked,
        InvitationsBlocked = e.InvitationsBlocked,
        Reason = e.Reason,
        CreatedTick = e.CreatedTick,
        CreatedAt = DateTimeOffset.UtcNow,
        UpdatedAt = DateTimeOffset.UtcNow
    };

    public async Task Project(SocialRestrictionLifted e, IDocumentOperations ops)
    {
        if (e.ActionId == Guid.Empty)
            return;

        var doc = await ops.LoadAsync<SocialRestrictionDocument>(e.ActionId);
        if (doc is not null)
            ops.Delete<SocialRestrictionDocument>(doc.Id);
    }
}
