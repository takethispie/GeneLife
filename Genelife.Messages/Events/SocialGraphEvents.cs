namespace Genelife.Messages.Events;

/// <summary>
/// The social graph's facts (P1f, <c>docs/plans/event-sourced-world-state.md</c> §5).
///
/// <para>
/// <b>Why these are keyed by player id and carry no network id.</b> The social graph is
/// <i>player-keyed, not entity-keyed</i>: an edge, a friend request, a privacy setting and a moderation
/// restriction are all identified by the player ids the client authenticates with, and none of them has an
/// ECS entity or a <c>NetworkId</c> behind it. That is also why they carry no <c>ulong</c> subject and
/// therefore reach no digest subject rule (see <c>DigestEventClassifier</c>) — there is no entity to name.
/// </para>
///
/// <para>
/// <b>One fact per directed edge, and its mirror is its own fact.</b> <c>SocialGraphService</c> stores
/// friendships and blocks in both directions and mutes in one, so an operation that mirrors an edge emits
/// two facts. A fold that flattens the per-player documents therefore reproduces the same directed edge list
/// the snapshot exports, with no fold-side mirroring rule to remember.
/// </para>
/// </summary>
public sealed record SocialEdgeFormed(
    string FromPlayerId,
    string ToPlayerId,
    string Kind,
    string Source,
    long SinceTick,
    long Tick);

/// <summary>One directed edge removed. Every removal path emits it — an unfriend, an unblock, and the
/// friend edges a block takes down with it.</summary>
public sealed record SocialEdgeRemoved(
    string FromPlayerId,
    string ToPlayerId,
    string Kind,
    long Tick);

/// <summary>A friend request created (always <c>Pending</c>; the deadline is on the document).</summary>
public sealed record SocialRequestCreated(
    Guid RequestId,
    string FromPlayerId,
    string ToPlayerId,
    string Kind,
    long CreatedTick,
    long ExpiresTick,
    long Tick);

/// <summary>
/// A pending request resolved by a person: <c>Accepted</c> (which also forms the friendship edges),
/// <c>Declined</c>, or <c>Cancelled</c> (withdrawn by either participant, or cancelled because a block landed
/// on top of it). Expiry is <b>not</b> here: it is a clock comparison against the document's
/// <c>ExpiresTick</c>, not a decision, and the same comparison runs at load.
/// </summary>
public sealed record SocialRequestAnswered(
    Guid RequestId,
    string FromPlayerId,
    string ToPlayerId,
    string Kind,
    string Status,
    long Tick);

/// <summary>
/// A player's privacy settings after the change. The three flags are <b>after-values</b>, the same rule P1d
/// used for a household's pooled-cash figures: the setting is a whole, not a delta, and a fold that had to
/// infer which flag moved would be guessing.
/// </summary>
public sealed record SocialSettingsChanged(
    string PlayerId,
    bool ShowDisplayName,
    bool AllowNearbyForNonFriends,
    bool FriendsOnlyMessages,
    long Tick);

/// <summary>
/// A moderation restriction applied to a player. <c>UntilTick</c> is the deadline the restriction lapses at;
/// the lapse itself is a clock comparison at read (and at load), not a fact.
/// </summary>
public sealed record SocialRestrictionApplied(
    Guid ActionId,
    string PlayerId,
    long UntilTick,
    bool ChatBlocked,
    bool ActivityBlocked,
    bool InvitationsBlocked,
    string Reason,
    long CreatedTick,
    long Tick);

/// <summary>A restriction lifted by a moderator before its deadline (<c>ModerationService</c>'s reversal).</summary>
public sealed record SocialRestrictionLifted(
    Guid ActionId,
    string PlayerId,
    long Tick);
