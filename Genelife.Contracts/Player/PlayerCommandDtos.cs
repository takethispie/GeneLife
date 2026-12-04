using System.Text.Json;
using System.Text.Json.Serialization;

namespace Genelife.Api.Commands;

/// <summary>
/// Stable player action codes shared by the browser, the hub and the HTTP
/// admission endpoint. Values are persisted in command results and must not be
/// renumbered.
/// </summary>
[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PlayerActionKind : byte
{
    ApplyForJob = 1,
    AcceptJobOffer = 2,
    QuitJob = 3,
    RequestHousing = 4,
    AcceptLease = 5,
    MoveOut = 6,
    PayArrears = 7,
    BuyItem = 8,
    ConsumeItem = 9,
    InvitePartner = 10,
    RespondToInvitation = 11,
    TryForChild = 12,
    NameChild = 13,
    ChooseContinuation = 14,
    InviteCohabit = 15,
    EndPartnership = 16,
    PerformVenueActivity = 17,

    /// <summary>Walk to the genos' own home. A movement verb: the catalogue renders it with its travel
    /// duration, and the walk itself is the existing <c>MoveIntent</c> path.</summary>
    GoHome = 18,

    /// <summary>Walk to the genos' own workplace. Same movement contract as <see cref="GoHome"/>.</summary>
    GoToWork = 19,

    /// <summary>Enter the building at the payload's <c>buildingNetworkId</c>. Requires the genos to be at
    /// the entrance (one tile), exactly the rule the use-building intent applies.</summary>
    EnterBuilding = 20,

    /// <summary>Talk to another resident. Committed as an action span only — there is no relationship
    /// model, social need or dialogue behind it (GLF-24, human ruling).</summary>
    TalkToGenos = 21,

    /// <summary>Sleep at home, until 06:30. The end is server arithmetic over the tick clock, never a
    /// client estimate (GLF-18).</summary>
    Sleep = 22,

    /// <summary>Shower at home: 100 ticks, 15 in-game minutes (GLF-18).</summary>
    Shower = 23,

    /// <summary>Use the toilet at home: 33 ticks, 5 in-game minutes (GLF-18).</summary>
    UseToilet = 24,

    /// <summary>
    /// Walk to a building the player names. GLF-85: every other movement verb goes only to the
    /// player's own home or workplace, so a shop the catalogue can name was a counter no dial could
    /// reach. Same route machinery and refusal vocabulary as <see cref="GoToWork"/>; the target is a
    /// building's network id, the token the catalogue already publishes for shops and venues.
    /// </summary>
    WalkToBuilding = 25
}

[JsonConverter(typeof(JsonStringEnumConverter))]
public enum PlayerCommandStatus : byte
{
    Accepted = 1,
    Rejected = 2,
    Applied = 3,
    Superseded = 4
}

/// <summary>
/// Transport-neutral player command envelope. The payload is typed per action
/// by <see cref="PlayerActionPayloads"/>; the client never sends authoritative
/// balances, positions or family state.
/// </summary>
public sealed record PlayerActionIntent : Intent
{
    public ulong GenosNetworkId { get; init; }
    public PlayerActionKind Kind { get; init; }
    public JsonElement Payload { get; init; }
    public Guid CommandId { get; init; } = Guid.NewGuid();
    public long SubmittedTick { get; init; }
}

public sealed record PlayerCommandResult(
    Guid CommandId,
    string PlayerId,
    PlayerActionKind Kind,
    PlayerCommandStatus Status,
    string? Code,
    string? Message,
    long AppliedTick);

/// <summary>
/// Typed payload shapes for every player action. Unknown JSON members are
/// ignored; missing required members are reported as <c>malformed_payload</c>.
/// </summary>
public static class PlayerActionPayloads
{
    public sealed record ApplyForJob(ulong PostingNetworkId, ulong OfficeNetworkId);
    public sealed record AcceptJobOffer(Guid OfferId);
    public sealed record QuitJob(string? Reason);
    public sealed record RequestHousing(ulong UnitNetworkId, ulong PropertyNetworkId);
    public sealed record AcceptLease(Guid OfferId);
    public sealed record MoveOut(ulong DestinationUnitNetworkId);
    public sealed record PayArrears(long AmountCents, bool RentOnly);
    public sealed record BuyItem(ulong StoreNetworkId, string CatalogItemId, int Quantity);
    public sealed record ConsumeItem(string CatalogItemId, int Quantity);
    public sealed record InvitePartner(ulong TargetGenosNetworkId, string? TargetPlayerId = null);
    public sealed record RespondToInvitation(Guid InvitationId, bool Accept);
    public sealed record TryForChild(ulong PartnerGenosNetworkId);
    public sealed record NameChild(ulong ChildNetworkId, string Name);
    public sealed record ChooseContinuation(string Policy);
    public sealed record InviteCohabit(string TargetPlayerId);
    public sealed record EndPartnership(string PartnerPlayerId, bool SplitHousehold = true);
    public sealed record PerformVenueActivity(string Activity);

    /// <summary>No fields: the destination is the genos' own home.</summary>
    public sealed record GoHome;

    /// <summary>No fields: the destination is the genos' own workplace.</summary>
    public sealed record GoToWork;

    /// <summary>The building to enter, by network id.</summary>
    public sealed record EnterBuilding(ulong BuildingNetworkId);

    /// <summary>The building to walk to, by network id — the same token <see cref="EnterBuilding"/> takes.</summary>
    public sealed record WalkToBuilding(ulong BuildingNetworkId);

    /// <summary>The resident to talk to, by genos network id.</summary>
    public sealed record TalkToGenos(ulong TargetGenosNetworkId);

    /// <summary>No fields: sleep at the genos' own home.</summary>
    public sealed record Sleep;

    /// <summary>No fields: shower at the genos' own home.</summary>
    public sealed record Shower;

    /// <summary>No fields: use the toilet at the genos' own home.</summary>
    public sealed record UseToilet;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static bool TryParse<T>(JsonElement payload, out T? value, out string? error)
        where T : class
    {
        value = null;
        error = null;

        if (payload.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null)
        {
            error = "A payload object is required.";
            return false;
        }

        if (payload.ValueKind != JsonValueKind.Object)
        {
            error = "The payload must be a JSON object.";
            return false;
        }

        try
        {
            value = payload.Deserialize<T>(JsonOptions);
        }
        catch (JsonException ex)
        {
            error = $"Malformed payload: {ex.Message}";
            return false;
        }

        if (value is null)
        {
            error = "The payload could not be read.";
            return false;
        }

        return true;
    }
}
