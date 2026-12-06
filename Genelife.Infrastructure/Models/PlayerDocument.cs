namespace Genelife.Api.Models;

/// <summary>
/// Player-life audit document, and since P1f the player's <b>social</b> document too. It is a rebuildable
/// projection over player events; the live engine is authoritative for the current tick.
///
/// <para>
/// <b>P1f: why the player-keyed social state lives here and not in a document of its own.</b> The social graph
/// is keyed by player id, not by ECS entity, and this document's identity <b>is</b> the player id
/// (<see cref="Id"/>), so adding a document per player would be a second file whose key is already this one.
/// What fits here is what the player <i>owns and has no identity of its own</i>: the three privacy settings
/// and the player's outgoing social edges — an edge has no id, only the key (from, to, kind), which is the same
/// argument P1d made for a household membership. What does <b>not</b> fit here is given its own document,
/// because it carries an identity and a lifetime of its own: a friend request (<see cref="SocialRequestDocument"/>,
/// keyed by the request id) and a moderation restriction (<see cref="SocialRestrictionDocument"/>,
/// keyed by the action id) — the same shape <c>RelationshipDocument</c> already has.
/// </para>
///
/// <para>
/// <b>Only the edges this player is the <c>From</c> side of are stored.</b> Friendships and blocks are mirrored
/// in the graph, so each direction is written on its own player's document and the loader flattens every
/// document's list back into the directed edge list. Nothing is inferred at load and no edge is doubled.
/// </para>
/// </summary>
public sealed class PlayerDocument
{
    public string Id { get; set; } = string.Empty;
    public ulong GenosNetworkId { get; set; }
    public string ContinuationPolicy { get; set; } = "Respawn";
    public bool AwaitingContinuation { get; set; }
    public bool Observer { get; set; }
    public bool Employed { get; set; }
    public string Position { get; set; } = string.Empty;
    public ulong CompanyNetworkId { get; set; }
    public ulong OfficeNetworkId { get; set; }
    public long SalaryCents { get; set; }
    public bool Housed { get; set; }
    public ulong HouseholdNetworkId { get; set; }
    public ulong UnitNetworkId { get; set; }
    public long RentCents { get; set; }
    public long CommandsApplied { get; set; }
    public Guid? LastCommandId { get; set; }
    public string? LastCommandKind { get; set; }
    public string? LastCommandStatus { get; set; }
    public string? LastCommandCode { get; set; }
    public long LastCommandTick { get; set; }
    public long UpdatedTick { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }

    // ---- P1f: the player's social state, keyed by player id -----------------------------------------

    /// <summary><c>SocialPrivacy.ShowDisplayName</c> (<c>social_settings_changed</c> after-value).</summary>
    public bool ShowDisplayName { get; set; } = true;

    /// <summary><c>SocialPrivacy.AllowNearbyForNonFriends</c> (<c>social_settings_changed</c> after-value).</summary>
    public bool AllowNearbyForNonFriends { get; set; } = true;

    /// <summary><c>SocialPrivacy.FriendsOnlyMessages</c> (<c>social_settings_changed</c> after-value).</summary>
    public bool FriendsOnlyMessages { get; set; }

    /// <summary>
    /// A <c>social_settings_changed</c> fact has folded here, so the three flags above are a decision and the loader
    /// hands this player a settings row. False means they were never stated, and the loader stores nothing: the
    /// registry derives the same defaults <c>SocialPrivacyRegistry.For</c> would, and a default is not a decision
    /// to persist. A flag rather than a tick, because a change at the world's epoch is tick 0 exactly as "never
    /// written" is.
    /// </summary>
    public bool SocialSettingsRecorded { get; set; }

    /// <summary>The tick the three flags were last stated (<c>social_settings_changed</c>).</summary>
    public long SocialSettingsTick { get; set; }

    /// <summary>The edges this player is the <c>From</c> side of (<c>social_edge_formed</c> / <c>social_edge_removed</c>).</summary>
    public List<SocialEdgeDocument> SocialEdges { get; set; } = [];

    /// <summary>The tick the social columns were last moved by a fact.</summary>
    public long SocialUpdatedTick { get; set; }
}
