namespace Genelife.Api.DTOs;

public sealed record PlayerOverviewStatus(
    int Players,
    int Active,
    int AwaitingContinuation,
    int Employed,
    int Housed,
    int PendingInvitations,
    long DeathsThisYear,
    long ContinuationsThisYear,
    long CommandsAppliedThisYear);

public sealed record PlayerEmploymentStatus(
    bool Employed,
    ulong CompanyId,
    ulong OfficeId,
    string Position,
    string Seniority,
    long SalaryCents,
    // GLF-67: what one ATTENDED SHIFT pays. Wages post at shift end, and one attended shift finishes the
    // day's work and pays the day's wage (SalaryCents / DaysPerMonth) — the first shift that ends on an
    // in-game day is the one that pays, the rest of that day's shifts are free. A day's wage, not a
    // 3.75-second shift's wage: 'shift' means what a player means by it. One attended shift finishes the
    // day's work and pays the day's wage; an interrupted shift pays the share it worked.
    long WagePerDayCents,
    bool AtWork,
    int ConsecutiveMissedShifts,
    long LastAttendedTick,
    // Why an UNEMPLOYED life has no seat, as numbers — the fact the dial's not_employed refusal leaves
    // out (GLF-73). Absent (null) when the life IS employed, when it is too young to be hired, or when
    // there is no tile to measure a walk from: the server says nothing it cannot measure. Never a
    // sentinel: a 0 would be a real count and a null is "nothing to say".
    PlayerSeatSearchStatus? SeatSearch = null);

/// <summary>
/// The stable outcome codes of <see cref="PlayerSeatSearchStatus.Outcome"/>. Codes are the contract;
/// the client owns every word of phrasing (GDD ch.08 §8.5(2)), exactly as with
/// <see cref="CauseCodes"/> and the refusal reasons.
/// </summary>
public static class SeatSearchOutcomes
{
    /// <summary>No posting in the world can take one more hire: there is no job to apply for.</summary>
    public const string NoOpenings = "no_openings";

    /// <summary>Seats exist, but no office holding one is within the walk budget of where the life stands.</summary>
    public const string NoneNear = "none_near";

    /// <summary>
    /// An opening's office door is inside the walk budget **as a straight line** from where the life
    /// stands. That is a distance fact, not an instruction to apply (GLF-79):
    /// <list type="bullet">
    /// <item>a straight line is a lower bound — the door may still have no route, so `near` does not
    /// promise a walk either;</item>
    /// <item><b>no catalogue verb walks a life to an office</b>: <c>ApplyForJob</c> itself requires
    /// arrival ("Walk to the office entrance first"), <c>EnterBuilding</c> requires arrival, and
    /// <c>GoToWork</c> needs an existing job. So a player in this state cannot take the work, and the
    /// client must say "there is work within reach" — never "apply".</item>
    /// </list>
    /// </summary>
    public const string Near = "near";
}

/// <summary>
/// "Why have I no job?" as facts (GLF-73). Published only for an unemployed adult, so the numbers
/// describe the state at the moment the player reads them — not the state at enrolment, which may have
/// changed since.
///
/// <para><b>What a re-read can and cannot tell you (GLF-79).</b> It can tell you where the work is and
/// whether the town has any. It <b>cannot</b> tell you that this life was <i>refused</i>: an employer's
/// refusal (<c>HiringSystem.TryHireApplicant</c>) is returned to its caller and persisted nowhere, so
/// "every employer refused on solvency" reads exactly like "never applied". The refusal is told at the
/// moment of the command, and this record must not pretend to remember it.</para>
///
/// <para><b>A straight line is a lower bound, not a route.</b> <see cref="NearOpenings"/> uses the
/// straight-line distance to an office door, which is never longer than the walk; it says a door is not
/// further than the budget, not that <see cref="TilePathfinder"/> finds a route to it. The walked number
/// is answered by the command when the player applies (the <c>GoToWork</c> refusal / route the dial
/// already returns), so nothing here claims a route.</para>
/// </summary>
/// <param name="Outcome">One of <see cref="SeatSearchOutcomes"/>.</param>
/// <param name="Postings">Every <c>JobPosting</c> in the world, open or closed.</param>
/// <param name="Openings">Seats that can be filled right now: an open seat on a posting, or spare
/// office capacity a seat could be reserved from — the same two arms enrolment hires through.</param>
/// <param name="NearOpenings">Of <see cref="Openings"/>, those whose office door is no further than
/// <see cref="WalkBudgetTiles"/> from where the life stands, measured in a STRAIGHT LINE — a lower bound
/// on the walk, not a route. The command answers the routed question when the player applies.</param>
/// <param name="NearestTilesStraightLine">The straight-line distance to the nearest office with an
/// open seat; <b>-1</b> when no such office has a door to walk to.</param>
/// <param name="WalkBudgetTiles">The budget the near test uses: one quarter of a day's walking.</param>
public sealed record PlayerSeatSearchStatus(
    string Outcome,
    int Postings,
    int Openings,
    int NearOpenings,
    int NearestTilesStraightLine,
    int WalkBudgetTiles);

public sealed record PlayerHousingStatus(
    bool Housed,
    ulong HouseholdId,
    ulong UnitId,
    ulong PropertyId,
    string? PropertyName,
    string? UnitNumber,
    string? Tier,
    long RentCents,
    long RentArrearsCents,
    long UtilityArrearsCents,
    bool LeaseActive,
    int FoodUnits,
    int HouseholdGoods);

public sealed record PlayerJobOfferStatus(
    Guid OfferId,
    ulong PostingId,
    string Position,
    long SalaryCents,
    long ExpiresTick);

public sealed record PlayerLeaseOfferStatus(
    Guid OfferId,
    ulong UnitId,
    ulong PropertyId,
    long RentCents,
    long ExpiresTick);

public sealed record PlayerInvitationStatus(
    Guid Id,
    ulong FromGenosId,
    ulong ToGenosId,
    string Kind,
    string Status,
    long ExpiresTick,
    long CreatedTick);

public sealed record PlayerActionAuditStatus(
    Guid CommandId,
    string Kind,
    string Status,
    string? Code,
    long Tick);

public sealed record PlayerLifeStatus(
    string PlayerId,
    ulong GenosNetworkId,
    string? Name,
    int Age,
    float Health,
    float Hunger,
    float Energy,
    float Hygiene,
    float Bladder,
    long WalletCents,
    long SavingsCents,
    bool IsAlive,
    bool AwaitingContinuation,
    string ContinuationPolicy,
    bool Observer,
    int NutritionBalance,
    int ConsecutivePoorDays,
    ulong? PartnerGenosId,
    string? PartnerName,
    int Children,
    PlayerEmploymentStatus Employment,
    PlayerHousingStatus Housing,
    PlayerJobOfferStatus? JobOffer,
    PlayerLeaseOfferStatus? LeaseOffer,
    IReadOnlyList<PlayerInvitationStatus> Invitations,
    IReadOnlyList<PlayerActionAuditStatus> RecentActions);

public sealed record PlayerLifePage(
    IReadOnlyList<PlayerLifeStatus> Items,
    int Total);

public sealed record PlayerMeStatus(
    PlayerLifeStatus Life,
    IReadOnlyList<PlayerInvitationStatus> PendingInvitations,
    IReadOnlyList<PlayerActionAuditStatus> RecentActions);

public sealed record PlayerRespawnStatus(
    bool Success,
    string? Code,
    string? Message,
    ulong GenosNetworkId,
    ulong ParentGenosNetworkId,
    string? Name,
    int Age);
