namespace Genelife.Social;

public enum PresenceState : byte { Online, Afk, InVenue, Offline }

public enum PresenceScope : byte { Nearby, Venue, Friend }

/// <summary>
/// Privacy-safe public presence record. It deliberately contains no wallet,
/// family, trait, job, health or utility fields.
/// </summary>
public sealed record PublicPresence(
    string PlayerId,
    string? DisplayName,
    ulong GenosNetworkId,
    int TileX,
    int TileY,
    ulong? BuildingNetworkId,
    PresenceState State,
    long LastSeenTick);

public sealed class SocialPrivacy
{
    public bool ShowDisplayName { get; set; } = true;
    public bool AllowNearbyForNonFriends { get; set; } = true;
    public bool FriendsOnlyMessages { get; set; }
}

public sealed record SocialPrivacySetting(
    string PlayerId,
    bool ShowDisplayName,
    bool AllowNearbyForNonFriends,
    bool FriendsOnlyMessages);

/// <summary>
/// Player privacy settings. Display names are derived from the genos and never stored as real names or
/// external identifiers.
///
/// <para>
/// <b>P1f: a change here is a fact.</b> <see cref="Set"/> emits <c>social_settings_changed</c> with the
/// <i>after-values</i> of the three flags; the fold writes them onto the player's document, and the loader
/// restores this registry from those documents rather than from the world snapshot's <c>socialSettings</c>
/// collection (which is still written and no longer read).
/// </para>
///
/// <para>
/// <b>A player with no fact has no stored row, and that is not a gap.</b> <see cref="For"/> hands out the same
/// defaults a missing row would produce, so a player whose settings were never changed is restored to exactly
/// the state it was in — the shape the snapshot also reaches, because its capture calls <see cref="For"/> for
/// every registered player before exporting and so writes a row of defaults per player.
/// </para>
/// </summary>
public sealed class SocialPrivacyRegistry
{
    private readonly Dictionary<string, SocialPrivacy> settings = new(StringComparer.Ordinal);

    /// <summary>Where a settings change's fact goes (P1f). Set by <c>SimulationEngine</c>; null emits nothing.</summary>
    public SocialFactSink? Facts { get; set; }

    public SocialPrivacy For(string playerId)
    {
        if (!settings.TryGetValue(playerId, out var privacy))
        {
            privacy = new SocialPrivacy();
            settings[playerId] = privacy;
        }
        return privacy;
    }

    public void Set(string playerId, SocialPrivacy privacy)
    {
        ArgumentNullException.ThrowIfNull(privacy);
        settings[playerId] = privacy;
        Facts?.Emit(new Genelife.Messages.Events.SocialSettingsChanged(
            playerId,
            privacy.ShowDisplayName,
            privacy.AllowNearbyForNonFriends,
            privacy.FriendsOnlyMessages,
            Facts.Now));
    }

    public IReadOnlyList<SocialPrivacySetting> Export() =>
        settings
            .OrderBy(pair => pair.Key, StringComparer.Ordinal)
            .Select(pair => new SocialPrivacySetting(
                pair.Key,
                pair.Value.ShowDisplayName,
                pair.Value.AllowNearbyForNonFriends,
                pair.Value.FriendsOnlyMessages))
            .ToArray();

    public void Restore(IEnumerable<SocialPrivacySetting> restored)
    {
        settings.Clear();
        foreach (var setting in restored)
        {
            settings[setting.PlayerId] = new SocialPrivacy
            {
                ShowDisplayName = setting.ShowDisplayName,
                AllowNearbyForNonFriends = setting.AllowNearbyForNonFriends,
                FriendsOnlyMessages = setting.FriendsOnlyMessages
            };
        }
    }
}
