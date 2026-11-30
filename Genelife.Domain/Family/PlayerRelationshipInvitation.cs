using Genelife.Components.Family;

namespace Genelife.Family;

/// <summary>
/// A player-keyed consent request. Unlike <see cref="FamilyInvitation"/>, this
/// record survives heir continuation: acceptance resolves each player's
/// current controlled genos and revalidates before creating any relationship.
/// </summary>
public sealed record PlayerRelationshipInvitation
{
    public Guid Id { get; init; }
    public string FromPlayerId { get; init; } = string.Empty;
    public string ToPlayerId { get; init; } = string.Empty;
    public FamilyInvitationKind Kind { get; init; }
    public FamilyInvitationStatus Status { get; init; }
    public long CreatedTick { get; init; }
    public long ExpiresTick { get; init; }
}

public sealed record PlayerRelationshipStatus(
    string PlayerId,
    string? PartnerPlayerId,
    ulong? PartnerGenosNetworkId,
    string? PartnerName,
    bool SharesHousehold,
    bool CanCohabit,
    IReadOnlyList<PlayerRelationshipInvitation> Invitations);

public readonly record struct PlayerRelationshipResult(
    bool Applied,
    string? Code,
    string? Message,
    PlayerRelationshipInvitation? Invitation = null,
    object? Data = null)
{
    public static PlayerRelationshipResult Success(
        string? message = null,
        PlayerRelationshipInvitation? invitation = null,
        object? data = null) =>
        new(true, null, message, invitation, data);

    public static PlayerRelationshipResult Reject(string code, string message) =>
        new(false, code, message);
}

public sealed class PlayerRelationshipOptions
{
    // Durations in clock units (see SimulationClock.ParseDuration), resolved
    // against the clock so a calendar rescale stretches them with it.
    public string InvitationLifetime { get; set; } = "1 month";
    public string DeclineCooldown { get; set; } = "6 months";

    public void Validate() { }
}

/// <summary>The player-relationship durations resolved to ticks against a clock.</summary>
public readonly record struct PlayerRelationshipDurations(int InvitationLifetime, int DeclineCooldown)
{
    public static PlayerRelationshipDurations Resolve(PlayerRelationshipOptions options, SimulationClock clock)
    {
        options.Validate();

        var durations = new PlayerRelationshipDurations(
            (int)clock.ParseDuration(options.InvitationLifetime),
            (int)clock.ParseDuration(options.DeclineCooldown));

        if (durations.InvitationLifetime < 1)
            throw new InvalidOperationException("InvitationLifetime must be positive.");
        if (durations.DeclineCooldown < 0)
            throw new InvalidOperationException("DeclineCooldown cannot be negative.");

        return durations;
    }
}
