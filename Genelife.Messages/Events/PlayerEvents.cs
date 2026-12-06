namespace Genelife.Messages.Events;

public sealed record PlayerProfileCreated(ulong GenosNetworkId, string PlayerId, long Tick);

public sealed record PlayerHired(
    string PlayerId,
    ulong GenosNetworkId,
    ulong CompanyNetworkId,
    ulong OfficeNetworkId,
    string Position,
    long SalaryCents,
    long Tick);

public sealed record PlayerQuitJob(
    string PlayerId,
    ulong GenosNetworkId,
    ulong CompanyNetworkId,
    string Reason,
    long Tick);

public sealed record PlayerTerminated(
    string PlayerId,
    ulong GenosNetworkId,
    ulong CompanyNetworkId,
    string Reason,
    long Tick);

public sealed record PlayerLeaseStarted(
    string PlayerId,
    ulong GenosNetworkId,
    ulong HouseholdNetworkId,
    ulong UnitNetworkId,
    long RentCents,
    long Tick);

public sealed record PlayerMoved(
    string PlayerId,
    ulong GenosNetworkId,
    ulong HouseholdNetworkId,
    ulong FromUnitNetworkId,
    ulong ToUnitNetworkId,
    long Tick);

/// <summary>
/// A player paid part of their household's arrears. <b>P1d:</b> the split says how much of the payment went to
/// rent and how much to utilities — <see cref="AmountCents"/> is the total and the two pots are what the
/// household's arrears are decremented by, so a household could not fold its arrears back from the total
/// alone. <c>null</c> means the fact predates P1d (P1d).
/// </summary>
public sealed record PlayerArrearsPaid(
    ulong GenosNetworkId,
    ulong HouseholdNetworkId,
    long AmountCents,
    long Tick,
    long? RentCents = null,
    long? UtilityCents = null);

public sealed record PlayerBoughtItem(
    ulong GenosNetworkId,
    ulong StoreNetworkId,
    string CatalogItemId,
    int Quantity,
    long AmountCents,
    long Tick);

public sealed record PlayerConsumedItem(
    ulong GenosNetworkId,
    string CatalogItemId,
    int Quantity,
    long Tick);

/// <summary>
/// An invitation was sent (P1f's social family, extended by P1n). <see cref="InvitationNetworkId"/> names the
/// <b>entity</b> the invitation lives in, and it is what tells the family invitation's fact from the player-keyed one:
/// a family <c>FamilyInvitation</c> component is a network-id entity the world can rebuild from a document, while a
/// <c>PlayerRelationshipInvitation</c> is keyed by player ids and has no network id at all (it rides the player's own
/// document and is still persisted in the snapshot). Both emitted this same fact before P1n with nothing to tell
/// them apart, which is why a family invitation's document would have been written for a player-keyed invitation
/// too. <b>0</b> states "this invitation has no entity": the player-keyed one.
/// </summary>
public sealed record PlayerInvited(
    ulong FromGenosNetworkId,
    ulong ToGenosNetworkId,
    Guid InvitationId,
    string Kind,
    long ExpiresTick,
    long Tick,
    ulong InvitationNetworkId = 0);

public sealed record PlayerInvitationResponded(
    ulong FromGenosNetworkId,
    ulong ToGenosNetworkId,
    Guid InvitationId,
    string Kind,
    bool Accepted,
    string? Code,
    long Tick);

public sealed record PlayerChildNamed(
    ulong ParentGenosNetworkId,
    ulong ChildGenosNetworkId,
    string Name,
    long Tick);

public sealed record PlayerAwaitingContinuation(
    ulong GenosNetworkId,
    string PlayerId,
    long Tick,
    string? Name = null,
    int Age = 0,
    string? Cause = null,
    bool CanRespawn = false);

public sealed record PlayerContinuationApplied(
    string PlayerId,
    ulong PreviousGenosNetworkId,
    ulong NewGenosNetworkId,
    string Policy,
    string? Code,
    long Tick,
    string? Name = null);

/// <summary>
/// Audit fact for every admitted player action. Written off the tick thread and
/// rebuildable; it is not part of the world snapshot.
/// </summary>
public sealed record PlayerCommandApplied(
    Guid CommandId,
    string PlayerId,
    ulong GenosNetworkId,
    string Kind,
    string Status,
    string? Code,
    long Tick);

/// <summary>
/// A player awaiting a continuation had a respawn child created for them (P1n): the child is a new genos whose parent
/// is the dead one, and the profile holds it as <c>PendingRespawnGenosNetworkId</c> until the continuation pass
/// attaches it. <b>Why an existing fact cannot carry it:</b> the creation also emits <c>ChildBorn</c> and
/// <c>BirthRecorded</c>, and both describe the <i>child</i> — its parents, its household, its name — while what the
/// load needs is the <i>player's</i> pointer at it, which is a different owner (and a child born to a pregnancy emits
/// the same two facts). Without it a reloaded player who died with a respawn pending could not find the genos that
/// was created for them, and the continuation pass would create a second one.
/// </summary>
public sealed record PlayerRespawnChildCreated(
    string PlayerId,
    ulong PreviousGenosNetworkId,
    ulong ChildNetworkId,
    long Tick);

public sealed record PlayerLifeMetricsRecorded(
    int Players,
    int AwaitingContinuation,
    int Employed,
    int Housed,
    long ContinuationsThisYear,
    long DeathsThisYear,
    long CommandsAppliedThisYear);

public sealed record PlayerAdminActionApplied(
    Guid CommandId,
    string Action,
    string IssuedBy,
    string PlayerId,
    string Reason,
    long Tick,
    string? Policy = null);

/// <summary>
/// A newly enrolled player's first life was given its starting state (GLF-61): the settle-in grant
/// (ledgered as <c>LedgerKind.Grant</c>, reference <c>player.onboarding.grant</c>), the household and
/// unit it was placed in, and the seat it was hired into. Zero on an id means the world had nothing
/// to give on that side (no vacant unit / no open seat / no shop) — the event states that rather than
/// guessing. Since GLF-73 the life also STANDS at the granted home's door, and the three walk numbers
/// below are the routed walks from there. Emitted at most once per life; a reconnect, an heir and a
/// restore emit nothing.
/// </summary>
public sealed record PlayerOnboarded(
    string PlayerId,
    ulong GenosNetworkId,
    long WalletCents,
    ulong HouseholdNetworkId,
    ulong UnitNetworkId,
    int FoodUnits,
    ulong OfficeNetworkId,
    ulong CompanyNetworkId,
    long SalaryCents,
    long Tick,
    /// <summary>
    /// Routed walking distance, in tiles, from the tile the genos actually stands on to the granted
    /// home's entry. <b>0</b> is the normal case: the life was placed at its home's door. <b>-1</b> means
    /// there is no walk to a home at all — none was granted, or no <c>MaxPathLength</c> route exists, or
    /// the world has no map (there is no tile geometry to walk). Above
    /// <c>PlayerOnboarding.WalkBudgetTiles</c> the home is one the slice's row 1 cannot reach in a single
    /// span — granted anyway, and stated here rather than hidden.
    /// </summary>
    int UnitWalkTiles = 0,
    /// <summary>
    /// As <c>UnitWalkTiles</c>, for the granted seat's office entry: <b>-1</b> when no seat was granted (or
    /// no route to it), otherwise the routed walk from the same tile.
    /// </summary>
    int OfficeWalkTiles = 0,
    /// <summary>
    /// The shop the first day's food comes from (the nearest office that can sell, since the grocer is an
    /// office in this world): 0 when the world has no shop with a placement at all.
    /// </summary>
    ulong ShopNetworkId = 0,
    /// <summary>
    /// As <c>UnitWalkTiles</c>, for that shop's entry: <b>-1</b> when no shop exists or none is routable.
    /// </summary>
    int ShopWalkTiles = 0);
