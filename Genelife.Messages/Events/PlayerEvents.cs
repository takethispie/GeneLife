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

public sealed record PlayerArrearsPaid(
    ulong GenosNetworkId,
    ulong HouseholdNetworkId,
    long AmountCents,
    long Tick);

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

public sealed record PlayerInvited(
    ulong FromGenosNetworkId,
    ulong ToGenosNetworkId,
    Guid InvitationId,
    string Kind,
    long ExpiresTick,
    long Tick);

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
/// unit it was placed in, and the seat it was hired into. Zero on a half means the world had nothing
/// to give on that side (no vacant unit / no open seat) — the event states that rather than guessing.
/// Emitted at most once per life; a reconnect, an heir and a restore emit nothing.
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
    /// Routed walking distance, in tiles, from the player's spawn to the granted home's entry:
    /// 0 when no home was granted, -1 when even a MaxPathLength route does not exist, otherwise the
    /// path's length. Above PlayerOnboarding.WalkBudgetTiles the home is one the slice's row 1 cannot
    /// walk in a single span — granted anyway, and stated here rather than hidden.
    /// </summary>
    int UnitWalkTiles = 0,
    /// <summary>As <c>UnitWalkTiles</c>, for the granted seat's office entry.</summary>
    int OfficeWalkTiles = 0);
