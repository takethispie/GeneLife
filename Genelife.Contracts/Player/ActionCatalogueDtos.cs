using System.Text.Json;
using System.Text.Json.Serialization;

namespace Genelife.Api.Commands;

/// <summary>
/// Versioning for the action catalogue envelope (GDD chapter 08 §8.5(1)). The shape version moves
/// when the <see cref="ActionCatalogue"/> or <see cref="ActionCatalogueEntry"/> shape changes; the
/// refusal enum version is derived from <see cref="PlayerRefusalVocabulary"/> so a dial that keys its
/// wording off a refusalCode can tell when the server's closed set moved underneath it.
/// </summary>
public static class ActionCatalogueVocabulary
{
    /// <summary>
    /// The wire shape of the catalogue envelope.
    ///
    /// <para><b>Bump for a BREAKING shape, not for an additive field.</b> <b>2</b> is the version that
    /// introduced <see cref="ActionCatalogueEntry.TargetPayload"/> (GLF-74). <b>Additive</b> fields —
    /// <see cref="ActionCatalogueEntry.NeedAffinity"/> on this version — <b>do not move it</b>: a client
    /// that does not know the field ignores it, and a client that reads the version must accept a
    /// <b>known set</b> of versions it can render (2 renders without the new fields, 3 would sort by
    /// them) rather than a single number. A version the client does not know is still refused — that is
    /// how SKEW becomes an empty dial, which is a regression, not a safety.</para>
    /// </summary>
    public const int ShapeVersion = 2;

    /// <summary>Mirror of the closed refusal set's derived version.</summary>
    public static string RefusalEnumVersion => PlayerRefusalVocabulary.RefusalEnumVersion;
}

/// <summary>
/// One dial verb in one context. <see cref="Available"/> is a rendering convenience; the actionable
/// half is <see cref="RefusalCode"/>: the dial and the dollhouse render from the code and must never
/// answer an unavailable verb with a bare boolean (GDD chapter 07 §7.6, AC-4a).
/// </summary>
/// <summary>
/// The need a dial row serves, and how urgent it is (GLF-75). Needs run <b>100 = satisfied, 0 = empty</b>
/// (low is urgent, <c>DecisionSystem.SelectNeed</c>), and <see cref="Urgency"/> makes that invertible
/// without the client knowing the scale: <b>0</b> = the need is at or above the level a genos acts on,
/// <b>1</b> = the need is empty. It is the fraction of the <c>DecisionSystem.CriticalThreshold</c> that has
/// been consumed, so "the lowest need is what the dial offers" becomes a wire fact.
///
/// <para><b>Ordering is the client's, and the enum order is not a priority.</b> Entries stay in
/// <see cref="PlayerActionKind"/> order because that order is the vocabulary's, not a ranking; a dial
/// orders by <see cref="Urgency"/>. <b>A row with no affinity is not urgent</b> — a fresh life's
/// <c>QuitJob</c> is first by enum value and was measured as the first pressable row, so pressing the
/// first entry of an unsorted catalogue fires the life (GLF-75). Destructive or irreversible rows carry no
/// affinity and must never be sorted above a need.</para>
/// </summary>
/// <param name="Need">Stable need token: <c>hunger</c>, <c>energy</c>, <c>hygiene</c>, <c>bladder</c>.</param>
/// <param name="Urgency">0..1, 1 = most urgent (see the type's remarks).</param>
public sealed record CatalogueNeedAffinity(string Need, double Urgency);

/// <param name="TargetHint">A stable, human-auditable token (<c>store:12</c>, <c>building:4</c>) —
/// never a request body.</param>
/// <param name="TargetPayload">
/// The exact request body this entry was evaluated with, published so the dial can submit it verbatim
/// without inventing an argument (GLF-74: <c>BuyItem</c> needs a store, an item and a quantity;
/// <c>ConsumeItem</c> needs the food). <b>Null is the answer when the verb is not available</b> — the
/// catalogue never hands the dial a body the server would refuse, and never a body of zeroes: a <c>0</c>
/// store id is a real store, a <c>0</c> quantity is a real refusal (the same rule GLF-72's money gets).
/// A client that supplies its own target in the request still gets that target evaluated, and the body
/// published back is the one it sent — the server never silently swaps the dial's argument.
/// </param>
public sealed record ActionCatalogueEntry(
    PlayerActionKind Kind,
    bool Available,
    string? RefusalCode,
    long CostCents,
    long DurationTicks,
    string? TargetHint,
    long AsOfTick,
    JsonElement? TargetPayload = null,
    CatalogueNeedAffinity? NeedAffinity = null);

/// <summary>
/// The catalogue read model for one player in one context. Entries are produced by the SAME
/// <c>PlayerActionService.Evaluate</c> the tick uses; the client never derives its own action list.
/// </summary>
public sealed record ActionCatalogue(
    string PlayerId,
    ulong GenosNetworkId,
    int ShapeVersion,
    string RefusalEnumVersion,
    long AsOfTick,
    IReadOnlyList<ActionCatalogueEntry> Entries);

/// <summary>
/// A candidate target for one kind, supplied by the caller as context. The payload has the same shape
/// the client would submit to <c>/api/player/actions</c>; the server evaluates it and decides.
/// </summary>
public sealed record ActionCatalogueTarget(
    PlayerActionKind Kind,
    JsonElement Payload);

/// <summary>
/// Request context for the catalogue read. Targets are optional: a kind without one is evaluated
/// against the typed empty payload for its kind, so an absent target reads as a refusal with a reason
/// rather than as a silent withholding.
/// </summary>
public sealed record ActionCatalogueRequest(
    ulong GenosNetworkId,
    long? AsOfTick = null,
    IReadOnlyList<ActionCatalogueTarget>? Targets = null);

/// <summary>
/// The typed empty payload for a kind, used when the catalogue has no caller-supplied target. Every
/// payload shape has a well-formed zero value, so a missing target surfaces as the domain's own
/// refusal (not_available, target_required, …) instead of a malformed_payload from an absent body.
/// </summary>
public static class ActionCataloguePayloads
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    public static JsonElement Empty(PlayerActionKind kind)
    {
        object? value = kind switch
        {
            PlayerActionKind.ApplyForJob => new PlayerActionPayloads.ApplyForJob(0, 0),
            PlayerActionKind.AcceptJobOffer => new PlayerActionPayloads.AcceptJobOffer(Guid.Empty),
            PlayerActionKind.QuitJob => new PlayerActionPayloads.QuitJob(null),
            PlayerActionKind.RequestHousing => new PlayerActionPayloads.RequestHousing(0, 0),
            PlayerActionKind.AcceptLease => new PlayerActionPayloads.AcceptLease(Guid.Empty),
            PlayerActionKind.MoveOut => new PlayerActionPayloads.MoveOut(0),
            PlayerActionKind.PayArrears => new PlayerActionPayloads.PayArrears(0, false),
            PlayerActionKind.BuyItem => new PlayerActionPayloads.BuyItem(0, string.Empty, 1),
            PlayerActionKind.ConsumeItem => new PlayerActionPayloads.ConsumeItem(string.Empty, 1),
            PlayerActionKind.InvitePartner => new PlayerActionPayloads.InvitePartner(0, null),
            PlayerActionKind.RespondToInvitation => new PlayerActionPayloads.RespondToInvitation(Guid.Empty, false),
            PlayerActionKind.TryForChild => new PlayerActionPayloads.TryForChild(0),
            PlayerActionKind.NameChild => new PlayerActionPayloads.NameChild(0, string.Empty),
            PlayerActionKind.ChooseContinuation => new PlayerActionPayloads.ChooseContinuation(string.Empty),
            PlayerActionKind.InviteCohabit => new PlayerActionPayloads.InviteCohabit(string.Empty),
            PlayerActionKind.EndPartnership => new PlayerActionPayloads.EndPartnership(string.Empty, true),
            PlayerActionKind.PerformVenueActivity => new PlayerActionPayloads.PerformVenueActivity(string.Empty),
            PlayerActionKind.GoHome => new PlayerActionPayloads.GoHome(),
            PlayerActionKind.GoToWork => new PlayerActionPayloads.GoToWork(),
            PlayerActionKind.EnterBuilding => new PlayerActionPayloads.EnterBuilding(0),
            PlayerActionKind.WalkToBuilding => new PlayerActionPayloads.WalkToBuilding(0),
            PlayerActionKind.TalkToGenos => new PlayerActionPayloads.TalkToGenos(0),
            PlayerActionKind.Sleep => new PlayerActionPayloads.Sleep(),
            PlayerActionKind.Shower => new PlayerActionPayloads.Shower(),
            PlayerActionKind.UseToilet => new PlayerActionPayloads.UseToilet(),
            _ => null
        };

        return value is null
            ? JsonSerializer.SerializeToElement(new { }, JsonOptions)
            : JsonSerializer.SerializeToElement(value, value.GetType(), JsonOptions);
    }
}