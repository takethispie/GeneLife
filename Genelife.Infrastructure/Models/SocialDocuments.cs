namespace Genelife.Api.Models;

/// <summary>
/// One outgoing social edge, as an entry inside the player's own document (P1f,
/// <c>docs/plans/event-sourced-world-state.md</c> §5).
///
/// <para>
/// <b>It has no identity of its own, which is why it is an entry and not a document.</b> The key of a directed
/// edge is the triple (from, to, kind) — the graph stores no id for it — so the pair (player, this entry) is the
/// whole identity, and every fact about it is appended to that player's stream. That is the same call P1d made
/// for a household membership: a thing whose only key is its owner is an entry in the owner's document.
/// </para>
/// </summary>
public sealed class SocialEdgeDocument
{
    /// <summary>The other end of the edge. The owning side is the player document's own id.</summary>
    public string ToPlayerId { get; set; } = "";

    /// <summary><c>SocialEdgeKind</c> as its name (<c>Friend</c>, <c>Block</c>, <c>Mute</c>).</summary>
    public string Kind { get; set; } = "";

    /// <summary><c>SocialEdge.SinceTick</c> (<c>social_edge_formed</c>).</summary>
    public long SinceTick { get; set; }

    /// <summary><c>SocialEdgeSource</c> as its name (<c>Request</c>, <c>Admin</c>, <c>Migration</c>, <c>Player</c>).</summary>
    public string Source { get; set; } = "";
}

/// <summary>
/// A friend request (P1f). It has a <b>Guid identity of its own</b> — the id the client answers — and a life it is
/// resolved by, so it is a document keyed by that id rather than an entry on either party's player document: an
/// entry on the requester's document would make the addressee's answer a write to somebody else's file.
///
/// <para>
/// <b>Status is what was decided, and expiry is what the clock says.</b> <c>Pending</c> / <c>Accepted</c> /
/// <c>Declined</c> / <c>Cancelled</c> come from <c>social_request_answered</c>; <c>Expired</c> is never folded,
/// because the graph derives it from <see cref="ExpiresTick"/> at read
/// (<c>SocialGraphService.ExpireRequestsLocked</c>) and the same comparison runs at load. A request document is
/// therefore kept after it lapses, exactly as the graph keeps the request — it is history the graph still
/// answers from, not a live row.
/// </para>
/// </summary>
public sealed class SocialRequestDocument
{
    /// <summary>The request id (<c>SocialRequest.Id</c>) — the client answers with it.</summary>
    public Guid Id { get; set; }

    public string FromPlayerId { get; set; } = "";

    public string ToPlayerId { get; set; } = "";

    /// <summary><c>SocialRequestKind</c> as its name.</summary>
    public string Kind { get; set; } = "";

    /// <summary><c>SocialRequestStatus</c> as its name, as the last answer left it.</summary>
    public string Status { get; set; } = "Pending";

    public long CreatedTick { get; set; }

    /// <summary>The deadline the graph expires it at — a column, not a fact.</summary>
    public long ExpiresTick { get; set; }

    public long UpdatedTick { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}

/// <summary>
/// A moderation restriction: the live enforcement record behind <c>SocialRestriction</c> (P1f). It is
/// <b>not</b> the moderation audit trail — <c>ModerationActionDocument</c> is, and it is deliberately out of this
/// phase: chat and audit records answer a retention question of their own and stay where they are.
///
/// <para>
/// <b>Keyed by the action id</b>, which is the identity a lift names (<c>ModerationService</c> reverses an action
/// by it). <see cref="UntilTick"/> is the deadline it lapses at, and the lapse is a tick comparison in
/// <c>SocialGraphService.ActiveRestriction</c> / <c>AnyRestriction</c> — the same comparison runs at load, so no
/// fact is emitted for it. Only an explicit lift (<c>social_restriction_lifted</c>) deletes this document.
/// </para>
/// </summary>
public sealed class SocialRestrictionDocument
{
    /// <summary>The moderation action id that applied it (<c>SocialRestriction.ActionId</c>).</summary>
    public Guid Id { get; set; }

    public string PlayerId { get; set; } = "";

    public long UntilTick { get; set; }

    public bool ChatBlocked { get; set; }

    public bool ActivityBlocked { get; set; }

    public bool InvitationsBlocked { get; set; }

    public string Reason { get; set; } = "";

    public long CreatedTick { get; set; }

    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
}
