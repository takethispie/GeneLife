namespace Genelife.Api.Persistence;

/// <summary>
/// <b>The entity half of a load, in memory only.</b> One <see cref="LoadedEntityState"/> is what
/// <see cref="IWorldLoader.LoadAsync"/> built from the projection's documents, handed to the restore by
/// <see cref="WorldLoadResult.Entities"/> and turned into ECS entities by <c>SimulationEngine.Restore</c>.
///
/// <para>
/// <b>This type is not the save.</b> It has no place in <see cref="PersistedWorldState"/> and nothing here is
/// serialised: since P2 a snapshot carries no entity collection at all
/// (<c>docs/plans/event-sourced-world-state.md</c> §5), because P1c–P1n moved all 22 of these behind documents. The
/// hand-over exists because the loader and the restore are two layers: the loader reads documents and refuses on
/// coverage, and the restore needs the rows in the order the old blob used to give it. Carrying them on the snapshot
/// instead is what made "drop the field" impossible — the save would have kept a copy of the world to feed a reader
/// that no longer read it.
/// </para>
///
/// <para>
/// <b>Nothing writes this from the world any more.</b> The per-entity capture that filled the blob's copies was
/// deleted with them; the only writer is the loader, and the only reader is the restore. The <c>Persisted…</c>
/// row types it holds stay where they were, in <c>PersistedWorldState.cs</c>: they are the persistence shapes the
/// documents are built into, and moving them would churn every document projection for a comment.
/// </para>
/// </summary>
public sealed class LoadedEntityState
{
    /// <summary>P1c: <c>GenosDocument</c> + the 600-tick checkpoint.</summary>
    public List<PersistedGenos> Genoses { get; init; } = [];

    /// <summary>P1g: <c>CompanyDocument</c>.</summary>
    public List<PersistedCompany> Companies { get; init; } = [];

    /// <summary>P1g: <c>OfficeDocument</c>.</summary>
    public List<PersistedOffice> Offices { get; init; } = [];

    /// <summary>P1g: <c>JobPostingDocument</c>.</summary>
    public List<PersistedPosting> Postings { get; init; } = [];

    /// <summary>P1g: <c>JobApplicationDocument</c>.</summary>
    public List<PersistedApplication> Applications { get; init; } = [];

    /// <summary>P1g: <c>LoanDocument</c>.</summary>
    public List<PersistedLoan> Loans { get; init; } = [];

    /// <summary>P1e: <c>PropertyDocument</c>.</summary>
    public List<PersistedProperty> Properties { get; init; } = [];

    /// <summary>P1e: <c>HousingUnitDocument</c>.</summary>
    public List<PersistedHousingUnit> HousingUnits { get; init; } = [];

    /// <summary>P1e: <c>HouseholdMeterDocument</c>, keyed by the household it is attached to.</summary>
    public List<PersistedHouseholdMeter> HouseholdMeters { get; init; } = [];

    /// <summary>P1d: <c>HouseholdDocument</c>.</summary>
    public List<PersistedHousehold> Households { get; init; } = [];

    /// <summary>P1d: the household documents' member lists, flattened into the edges the restore expects.</summary>
    public List<PersistedHouseholdMember> HouseholdMembers { get; init; } = [];

    /// <summary>P1f: <c>RelationshipDocument</c>, live edges only (a null ended tick).</summary>
    public List<PersistedRelationship> Relationships { get; init; } = [];

    /// <summary>P1f: the players' own <c>PlayerDocument</c>s.</summary>
    public List<PersistedSocialEdge> SocialEdges { get; init; } = [];

    /// <summary>P1f: <c>SocialRequestDocument</c>.</summary>
    public List<PersistedSocialRequest> SocialRequests { get; init; } = [];

    /// <summary>P1f: the privacy columns of the players' own <c>PlayerDocument</c>s.</summary>
    public List<PersistedSocialSettings> SocialSettings { get; init; } = [];

    /// <summary>P1f: <c>SocialRestrictionDocument</c>.</summary>
    public List<PersistedSocialRestriction> SocialRestrictions { get; init; } = [];

    /// <summary>P1n: <c>PregnancyDocument</c>.</summary>
    public List<PersistedPregnancy> Pregnancies { get; init; } = [];

    /// <summary>P1n: <c>TrustDocument</c>.</summary>
    public List<PersistedTrust> Trusts { get; init; } = [];

    /// <summary>P1n: <c>StateCareDocument</c>, keyed by the child it belongs to.</summary>
    public List<PersistedStateCare> StateCare { get; init; } = [];

    /// <summary>P1n: <c>EstateDocument</c> — the settlement queue the death pass fills and the monthly pass drains.</summary>
    public List<PersistedEstateRequest> EstateQueue { get; init; } = [];

    /// <summary>P1n: the profile columns of the players' own <c>PlayerDocument</c>s.</summary>
    public List<PersistedPlayerProfile> PlayerProfiles { get; init; } = [];

    /// <summary>P1n: <c>FamilyInvitationDocument</c>, keyed by the Guid the world mints.</summary>
    public List<PersistedFamilyInvitation> FamilyInvitations { get; init; } = [];
}
