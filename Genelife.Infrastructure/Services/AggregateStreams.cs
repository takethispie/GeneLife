using System.Security.Cryptography;
using System.Text;
using Genelife.Messages.Events;

namespace Genelife.Api.Services;

/// <summary>
/// The aggregate stream an event belongs to (P1b, <c>docs/plans/event-sourced-world-state.md</c> §3.1 and
/// §4).
///
/// <para>
/// <b>Why streams had to change.</b> The writer used to append every event to <b>one stream per event
/// type</b> — a deterministic id derived from the CLR type. Nothing was wrong with that while no stream
/// was ever reconstituted, but it makes compaction impossible: measured on the dev store, <b>138 186
/// events sat across 138 186 distinct streams</b>, 1:1. Folding such a stream replaces one event with one
/// snapshot and deletes one event: no bound, no benefit. Compaction only means something when a stream is
/// an <b>aggregate</b>, because folding it retires the events of that one entity.
/// </para>
///
/// <para>
/// <b>The identities.</b> <c>genos-&lt;networkId&gt;</c>, <c>household-&lt;networkId&gt;</c>,
/// <c>unit-&lt;networkId&gt;</c>, <c>company-&lt;networkId&gt;</c>, <c>player-&lt;playerId&gt;</c> (added by P1f, whose
/// family is player-keyed rather than entity-keyed) and <c>world</c> for world-scoped
/// facts and for the 600-tick checkpoint (which is a fact about many aggregates at once). An event that
/// belongs to no aggregate stays on <c>world</c> — that is the rule, not a fallback that hides a
/// mis-routing: population, map, market and metric events genuinely have no owning entity.
/// </para>
///
/// <para>
/// <b>Why the physical id is still a GUID.</b> Marten's stream identity in this store is
/// <see cref="Guid"/>; switching the whole event store to string stream ids would change
/// <c>mt_streams.id</c> and <c>mt_events.stream_id</c> and break an existing database's schema, which is
/// not this phase's business. So the <b>aggregate key</b> above is hashed the same way the old per-type
/// id was — SHA-256 of a namespaced key, first 16 bytes as a GUID — and that is the stream id Marten
/// sees. The discipline is unchanged; only the key it is applied to changed from the event type to the
/// aggregate. <see cref="KeyFor"/> is the legible half, and the log line the writer prints names it.
/// </para>
/// </summary>
public static class AggregateStreams
{
    /// <summary>The stream every event with no owning aggregate is appended to.</summary>
    public const string WorldKey = "world";

    /// <summary>
    /// Namespace prefix of the hash. Kept from the per-type ids so the derivation is literally the same
    /// function of a different key; a stream id can therefore still be recomputed from its key alone.
    /// </summary>
    private const string IdPrefix = "genelife:mt_stream:";

    public static string Genos(ulong networkId) => "genos-" + networkId;
    public static string Household(ulong networkId) => "household-" + networkId;
    public static string Unit(ulong networkId) => "unit-" + networkId;
    public static string Company(ulong networkId) => "company-" + networkId;

    /// <summary>
    /// A company id of 0 names nobody — an entity the event never resolved — so such a fact stays on <c>world</c>
    /// rather than opening a <c>company-0</c> stream (P1g's application and seat facts, whose ids come off entity
    /// references and can be 0 when the entity is already gone).
    /// </summary>
    private static string CompanyOrWorld(ulong networkId) =>
        networkId == 0 ? WorldKey : Company(networkId);

    /// <summary>
    /// P1f: the player. The social family is player-keyed rather than entity-keyed — an edge, a friend request, a
    /// privacy setting and a restriction are all keyed by the id the client authenticates with, and none of them
    /// has a network id behind it — so the player is the aggregate its facts belong to. Until P1f no fact was
    /// player-scoped, which is why this identity is new with this family.
    /// </summary>
    public static string Player(string playerId) => "player-" + playerId;

    /// <summary>A player id of "" names nobody, so the fact stays on <c>world</c> rather than opening a
    /// <c>player-</c> stream.</summary>
    private static string PlayerOrWorld(string playerId) =>
        string.IsNullOrWhiteSpace(playerId) ? WorldKey : Player(playerId);

    /// <summary>
    /// P1n: a trust. One entity per depositing estate, with its own network id and a lifetime (deposit at creation,
    /// release and destruction) that no other aggregate owns, so the trust is the aggregate its facts belong to — the
    /// same argument the loan identity makes for a company's loan.
    /// </summary>
    public static string Trust(ulong networkId) => "trust-" + networkId;

    /// <summary>
    /// P1n: a family invitation, keyed by the Guid the world mints for it. Both of the invitation's facts carry that
    /// Guid — the creation and the response — so it is the invitation's stable identity even when the player-keyed
    /// <c>PlayerRelationshipInvitation</c> is the one being resolved (that one has no network id at all). A Guid is
    /// the aggregate key here for the reason P1g gave an application one: the invitation is what the facts are about,
    /// it is created by one action and resolved by another, and it is answered by its id.
    /// </summary>
    public static string FamilyInvitation(Guid invitationId) => "family-invitation-" + invitationId.ToString("N");

    private static string FamilyInvitationOrWorld(Guid invitationId) =>
        invitationId == Guid.Empty ? WorldKey : FamilyInvitation(invitationId);

    /// <summary>The stream id for an aggregate key. Deterministic: the same key is the same stream, forever.</summary>
    public static Guid IdFor(string aggregateKey)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(IdPrefix + aggregateKey));
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>The stream id an event is appended to.</summary>
    public static Guid For(object @event) => IdFor(KeyFor(@event));

    /// <summary>
    /// The aggregate key an event belongs to. A network id of 0 means the event names no entity (some
    /// administrative facts carry 0 for "nothing"), and such an event stays on <c>world</c> rather than
    /// opening a <c>genos-0</c> stream.
    /// </summary>
    public static string KeyFor(object @event) => @event switch
    {
        // ---- genos-scoped facts -------------------------------------------------------------
        GenosCreated e => Genos(e.NetworkId),
        GenosDeleted e => Genos(e.NetworkId),
        GenosNeedsChanged e => Genos(e.NetworkId),
        GenosActionStarted e => Genos(e.NetworkId),
        GenosActionCompleted e => Genos(e.NetworkId),
        GenosAged e => Genos(e.GenosNetworkId),
        MaxAgeReached e => Genos(e.GenosNetworkId),
        LifeStageChanged e => Genos(e.GenosNetworkId),
        HealthDeclined e => Genos(e.GenosNetworkId),
        HealthRestored e => Genos(e.GenosNetworkId),
        CareNeeded e => Genos(e.GenosNetworkId),
        MedicalCarePurchased e => Genos(e.GenosNetworkId),
        GenosDied e => Genos(e.GenosNetworkId),
        EstateSettlementRequested e => Genos(e.GenosNetworkId),
        EstateSettled e => Genos(e.GenosNetworkId),
        EscheatRecorded e => Genos(e.GenosNetworkId),
        SkillMilestoneReached e => Genos(e.GenosNetworkId),
        StudentEnrolled e => Genos(e.GenosNetworkId),
        StudentUnenrolled e => Genos(e.GenosNetworkId),
        StudentGraduated e => Genos(e.GenosNetworkId),
        ShiftStarted e => Genos(e.GenosNetworkId),
        ShiftEnded e => Genos(e.GenosNetworkId),
        ShiftInterrupted e => Genos(e.GenosNetworkId),
        AttendanceRecorded e => Genos(e.GenosNetworkId),
        PerformanceReview e => Genos(e.GenosNetworkId),
        EmployeeWarned e => Genos(e.GenosNetworkId),
        PromotionGranted e => Genos(e.GenosNetworkId),
        DemotionApplied e => Genos(e.GenosNetworkId),
        SalaryAdjusted e => Genos(e.GenosNetworkId),
        EmployeeRetired e => Genos(e.GenosNetworkId),
        Retired e => Genos(e.GenosNetworkId),
        PensionPaid e => Genos(e.GenosNetworkId),
        PensionReduced e => Genos(e.GenosNetworkId),
        PensionAccrued e => Genos(e.GenosNetworkId),
        UnemploymentStarted e => Genos(e.GenosNetworkId),
        BenefitPaid e => Genos(e.GenosNetworkId),
        BenefitExhausted e => Genos(e.GenosNetworkId),
        UnemploymentEnded e => Genos(e.GenosNetworkId),
        ImmigrantArrived e => Genos(e.GenosNetworkId),
        AppearanceDerived e => Genos(e.GenosNetworkId),
        AppearanceMigrated e => Genos(e.GenosNetworkId),
        AppearanceVersionChanged e => Genos(e.GenosNetworkId),
        BirthRecorded e => Genos(e.ChildNetworkId),
        GuardianshipAssigned e => Genos(e.ChildNetworkId),
        StateCareOpened e => Genos(e.ChildNetworkId),
        StateCareClosed e => Genos(e.ChildNetworkId),
        // P1n: a trust is its own aggregate; an estate's request and settlement are the deceased genos's.
        TrustOpened e => Trust(e.TrustNetworkId),
        TrustGuardianReassigned e => Trust(e.TrustNetworkId),
        TrustReleased e => Trust(e.TrustNetworkId),
        // P1n: an invitation is keyed by the Guid both of its facts carry.
        PlayerInvited e => FamilyInvitationOrWorld(e.InvitationId),
        PlayerInvitationResponded e => FamilyInvitationOrWorld(e.InvitationId),
        SavingsDeposited e => Genos(e.GenosId),
        SavingsWithdrawn e => Genos(e.GenosId),
        SavingsInterestPaid e => Genos(e.GenosId),
        PurchaseBooked e => Genos(e.GenosId),
        InheritancePaid e => Genos(e.HeirNetworkId),
        // A wage is paid to one employee of one company; the employee is the aggregate the payslip
        // changes, and the company's ledger is folded from the company-scoped payroll facts.
        WagesPaid e => Genos(e.GenosId),
        WagesDeferred e => Genos(e.GenosId),
        WageArrearsSettled e => Genos(e.GenosId),

        // ---- household-scoped facts ---------------------------------------------------------
        HouseholdFormed e => Household(e.HouseholdId),
        HouseholdDissolved e => Household(e.HouseholdId),
        HouseholdHeadChanged e => Household(e.HouseholdId),
        HouseholdMemberJoined e => Household(e.HouseholdId),
        HouseholdMemberLeft e => Household(e.HouseholdId),
        HouseholdMemberRoleChanged e => Household(e.HouseholdId),
        HouseholdMerged e => Household(e.HouseholdId),
        HouseholdSplit e => Household(e.HouseholdId),
        // P1d: the household family's own residuals — the rent a tenancy is adjusted to, the month-to-month
        // rent-burden counter, and the arrears an estate settled.
        HouseholdRentAdjusted e => Household(e.HouseholdId),
        HouseholdOverburdenRecorded e => Household(e.HouseholdId),
        HouseholdArrearsSettled e => Household(e.HouseholdId),
        HouseholdIncomeChanged e => Household(e.HouseholdNetworkId),
        TenancyStarted e => Household(e.HouseholdId),
        RentPaid e => Household(e.HouseholdId),
        RentMissed e => Household(e.HouseholdId),
        RentArrearsCleared e => Household(e.HouseholdId),
        LateFeeApplied e => Household(e.HouseholdId),
        UtilityBillPaid e => Household(e.HouseholdId),
        UtilityArrearsRecorded e => Household(e.HouseholdId),
        // P1e: the meter is the household's, so its monthly reading is appended to the household's stream.
        UtilityMeterRead e => Household(e.HouseholdNetworkId),
        UtilityServiceCutOff e => Household(e.HouseholdNetworkId),
        UtilityOutageApplied e => Household(e.HouseholdNetworkId),
        GroceryPurchase e => Household(e.HouseholdNetworkId),
        TenantEvicted e => Household(e.HouseholdId),
        TenantNoticeIssued e => Household(e.HouseholdId),
        HouseholdRelocated e => Household(e.HouseholdId),
        HouseholdHomeless e => Household(e.HouseholdId),
        HouseholdMoved e => Household(e.HouseholdId),
        HomePurchased e => Household(e.HouseholdId),
        HomeSold e => Household(e.HouseholdId),
        ChildBenefitPaid e => Household(e.HouseholdNetworkId),
        ChildCostPaid e => Household(e.HouseholdNetworkId),

        // ---- unit-scoped facts --------------------------------------------------------------
        HousingUnitUpdated e => Unit(e.UnitId),
        UnitCondemned e => Unit(e.UnitId),
        // P1e: a unit's creation and its monthly condition are the unit's own aggregate. The arrival reserve's
        // mark is not: one TopUp pass marks units of several properties at once, so it stays on `world` (the
        // default below) — the mark itself lives on each unit's document.
        HousingUnitBuilt e => Unit(e.UnitId),
        UnitConditionAssessed e => Unit(e.UnitId),

        // ---- company-scoped facts -----------------------------------------------------------
        CompanyCreated e => Company(e.NetworkId),
        CompanyDeleted e => Company(e.NetworkId),
        EmployeeHired e => Company(e.CompanyId),
        EmployeeFired e => Company(e.CompanyId),
        EmployeeResigned e => Company(e.CompanyId),
        PayrollShortfall e => Company(e.CompanyId),
        PayrollCycleCompleted e => Company(e.CompanyId),
        CompanyRevenueBooked e => Company(e.CompanyId),
        OfficeCostCharged e => Company(e.CompanyId),
        CorporateTaxDeferred e => Company(e.CompanyId),
        CorporateTaxAssessed e => Company(e.CompanyId),
        RecruitmentFeeCharged e => Company(e.CompanyId),
        CompanyRestructured e => Company(e.CompanyId),
        CompanyLiquidated e => Company(e.CompanyId),
        CapitalInjected e => Company(e.CompanyId),
        OfficeCreated e => Company(e.CompanyId),
        // An office update and a closure name only the office, and an office has no aggregate of its own in the
        // identity set, so they stay on `world` rather than opening an `office-<id>` stream this plan does not have.
        OfficeUpdated e => WorldKey,
        OfficeClosed e => WorldKey,
        JobPostingOpened e => Company(e.CompanyId),
        JobPostingClosed e => Company(e.CompanyId),
        JobPostingSalaryAdjusted e => Company(e.CompanyId),
        JobSeatReserved e => WorldKey,
        JobSeatReleased e => WorldKey,
        // P1g: an application has no company of its own until it names one, and its identity is its own Guid — the
        // aggregate it belongs to is the company that receives it, exactly as a posting's is.
        JobApplicationSubmitted e => CompanyOrWorld(e.CompanyNetworkId),
        JobApplicationResolved e => CompanyOrWorld(e.CompanyNetworkId),
        JobApplicationRemoved e => WorldKey,
        CompanySolvencyAssessed e => Company(e.CompanyId),
        CompanyRevenueSettled e => CompanyOrWorld(e.CompanyId),
        LoanIssued e => Company(e.CompanyId),
        LoanPaymentMade e => Company(e.CompanyId),
        LoanPaymentMissed e => Company(e.CompanyId),
        LoanDefaulted e => Company(e.CompanyId),

        // ---- player-scoped facts (P1f, and P1n's profile facts) --------------------------------
        PlayerRespawnChildCreated e => PlayerOrWorld(e.PlayerId),
        // The social family: a mirrored edge emits one fact per direction, so each direction lands on its own
        // player's stream. A request, a restriction and a setting are all keyed by the player they are about.
        SocialEdgeFormed e => PlayerOrWorld(e.FromPlayerId),
        SocialEdgeRemoved e => PlayerOrWorld(e.FromPlayerId),
        SocialRequestCreated e => PlayerOrWorld(e.FromPlayerId),
        SocialRequestAnswered e => PlayerOrWorld(e.FromPlayerId),
        SocialSettingsChanged e => PlayerOrWorld(e.PlayerId),
        SocialRestrictionApplied e => PlayerOrWorld(e.PlayerId),
        SocialRestrictionLifted e => PlayerOrWorld(e.PlayerId),

        // ---- world-scoped facts -------------------------------------------------------------
        // The checkpoint: state about every aggregate at once, so it has no owning entity.
        WorldCheckpoint => WorldKey,
        // Map, population, property, construction, market, fiscal, metric and audit facts: no
        // aggregate in the P1b identity set owns them, so they stay on `world`.
        _ => WorldKey,
    };
}
