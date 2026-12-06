namespace Genelife.Api.Persistence;

/// <summary>
/// <b>The save.</b> One capture's <b>non-entity</b> state — the world's specification, seed and option bags, the
/// tick, the chunk store and journal, the metric histories and the map plane <b>pointer</b> (P1) — plus the ten
/// entity collections a load still reads.
///
/// <para>
/// <b>P2 — the blob stops being a world copy</b> (<c>docs/plans/event-sourced-world-state.md</c> §5). P1c-P1n moved
/// 22 entity collections behind documents, so this type has no field for any of them: <c>genoses</c> (P1c),
/// <c>households</c> + <c>householdMembers</c> (P1d), <c>properties</c> + <c>housingUnits</c> + <c>householdMeters</c>
/// (P1e), <c>relationships</c> + <c>socialEdges</c> + <c>socialRequests</c> + <c>socialSettings</c> +
/// <c>socialRestrictions</c> (P1f), <c>companies</c> + <c>offices</c> + <c>postings</c> + <c>applications</c> +
/// <c>loans</c> (P1g) and <c>pregnancies</c> + <c>trusts</c> + <c>stateCare</c> + <c>estateQueue</c> +
/// <c>playerProfiles</c> + <c>familyInvitations</c> (P1n) are <b>deleted, not emptied</b> — a list defaulting to an
/// empty array is a collection that can come back. Their entity state lives once, in documents, and reaches the
/// restore through <see cref="LoadedEntityState"/>, an in-memory hand-over that is never serialised.
/// </para>
///
/// <para>
/// <b>The ten collections that stay are the ones a load still reads</b>, and each names its reader and the family
/// (or decision) that removes it. None of them is entity state this phase could simply drop: dropping one is a
/// phase that gives its reader a document or a fold, not a field deletion.
/// </para>
///
/// <para>
/// <b>Schema 21, unchanged, and that is the justified choice rather than an omission.</b> A schema-21 save written
/// before P2 carries the 22 collections and one written after it does not, and System.Text.Json ignores members it
/// does not know. So <b>an old save still restores</b>: it is read for the ten kept collections and for everything
/// else this type holds, and its entity state comes from the documents exactly as a new save's does. The payload got
/// smaller; the version did not change shape under the reader, so bumping it would refuse a save that loads
/// correctly. Nothing is upgraded and there is no wipe line to state.
/// </para>
/// </summary>
public sealed class PersistedWorldState
{
    /// <summary>
    /// 21 — <b>the tile plane is stored, not rebuilt</b> (P1,
    /// <c>docs/plans/event-sourced-world-state.md</c> §3.2 and §5). <see cref="PersistedMap.Plane"/> is a
    /// <b>required pointer</b> at this version: the world identity, the plane's encoding version, its
    /// dimensions and the SHA-256 of its payload, resolved against the <c>map_planes</c> table at boot so
    /// a start decodes its terrain instead of generating it. The pointer is a pointer — no tiles ride the
    /// snapshot, so a capture stays the size it was at 20.
    ///
    /// 21 is also the version at which <b>the payload stops carrying entity collections</b> (P2, §5): the
    /// version is not bumped because a pre-P2 save of the same number still restores (see the type's summary).
    ///
    /// 20 — the world save lives in Postgres, in the same database as the events and the documents
    /// (P0). The payload is the same shape 19 carried; what changed is where it lives (<c>snapshots</c>
    /// beside the document tables) and that there is no migration ladder any more.
    ///
    /// 19 — the mutable world is saved: the explicit generation spec plus the chunk store's baked
    /// records, journal deltas and revisions (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P4).
    /// 18 and earlier carried the spec only ("the seed is the save"), so every edit was lost on restart.
    ///
    /// <para>
    /// A schema-20 save carries no plane pointer, so it is refused by
    /// <see cref="SnapshotSchemaVersionException"/> — both versions named — rather than upgraded: a 20
    /// save would have to generate the plane it is missing, which is the boot this version exists to end.
    /// </para>
    /// </summary>
    public const int CurrentSchemaVersion = 21;

    public int SchemaVersion { get; set; }
    public long Tick { get; set; }
    public int RandomSeed { get; set; } = 1;
    public bool BalanceBackfilled { get; set; }
    public Genelife.Economy.EconomyOptions? EconomyOptions { get; set; }
    public Genelife.Housing.HousingOptions? HousingOptions { get; set; }
    public Genelife.Family.GeneticsOptions? GeneticsOptions { get; set; }
    public Genelife.Family.RelationshipOptions? RelationshipOptions { get; set; }
    public Genelife.Family.ReproductionOptions? ReproductionOptions { get; set; }
    public Genelife.Family.FamilyHousingPolicy? FamilyHousingPolicy { get; set; }
    public Genelife.Family.InheritanceOptions? InheritanceOptions { get; set; }
    public Genelife.Family.GuardianshipOptions? GuardianshipOptions { get; set; }
    public string AttractionModelVersion { get; set; } = Genelife.Family.AttractionCoefficients.CurrentVersion;
    /// <summary>The plane's pointer plus the generator spec and the chunk store (P1). Not entity state.</summary>
    public PersistedMap Map { get; set; } = new();
    public List<PersistedPlacement> Placements { get; set; } = [];
    public bool HousingMigrated { get; set; }
    public bool LifecycleMigrated { get; set; }
    /// <summary>
    /// <b>Kept: read at load by <c>RestoreEconomyState</c>.</b> A company's per-cycle buffer of consumer demand that
    /// the revenue pass empties every pay cycle, so a fact per purchase would state something the next cycle deletes.
    /// Removed by the decision that gives the revenue pass a settled-cycle fold (P1g's stated P2 debt, in this
    /// phase's follow-up list as the pending-revenue family).
    /// </summary>
    public List<PersistedPendingRevenue> PendingRevenue { get; set; } = [];
    public List<PersistedEconomySnapshot> MetricHistory { get; set; } = [];
    /// <summary>
    /// <b>Kept: read at load by <c>RestoreEconomyState</c>.</b> A construction project is the housing-development
    /// family's entity (P1e left it: "projects, not units") and no phase has claimed it. Removed when that family gets
    /// its own phase.
    /// </summary>
    public List<PersistedConstructionProject> ConstructionProjects { get; set; } = [];
    public List<PersistedHousingSnapshot> HousingMetricHistory { get; set; } = [];
    public PersistedHousingMarket HousingMarket { get; set; } = new();
    /// <summary>
    /// <b>Kept: read at load by <c>RestoreOrganisations</c>, which rebuilds the school entity.</b> A school is the
    /// education family's entity, never claimed by a P1 phase, and it has no document. Removed by the education
    /// family's phase.
    /// </summary>
    public List<PersistedSchool> Schools { get; set; } = [];
    public List<PersistedPopulationSnapshot> LifecycleMetricHistory { get; set; } = [];
    /// <summary>
    /// <b>Kept: read at load by <c>RestoreEconomyState</c>, which fills <c>LifeContext.MortalityLog</c>.</b> The
    /// population metrics (ages at death, cause counts) and <c>/api/simulation/lifecycle</c> read that at load, while
    /// every field of a record is restated by <c>genos_died</c> — so this is world-scoped history waiting for its two
    /// readers to fold the death facts. Removed by that decision (the mortality-log family).
    /// </summary>
    public List<PersistedMortalityRecord> MortalityLog { get; set; } = [];
    /// <summary>
    /// <b>Kept: read at load by <c>RestorePlayers</c>, which hands it to the player registry.</b> The player's
    /// <i>life</i> state (employment, the pantry, the pending job and lease offers) is player-keyed state no document
    /// carries yet. Removed by the player-lives-and-service-links family.
    /// </summary>
    public List<PersistedPlayerLife> PlayerLives { get; set; } = [];
    /// <summary>
    /// <b>Kept: read at load by <c>RestorePlayers</c>.</b> Player-keyed relationship invitations ride the player
    /// registry's own snapshot list, and P1n's family-invitation document deliberately covers only the
    /// <c>FamilyInvitation</c> <i>entity</i> (see <c>PlayerInvited.InvitationNetworkId</c>). Removed by the
    /// player-lives-and-service-links family.
    /// </summary>
    public List<PersistedPlayerRelationshipInvitation> PlayerRelationshipInvitations { get; set; } = [];
    /// <summary>
    /// <b>Kept: read at load by <c>RestoreConsumption</c>.</b> The city's utility networks are world-scoped state with
    /// no owning entity — the ruling P1e made when it left them out. Removed by the utility-networks family.
    /// </summary>
    public List<PersistedUtilityNetwork> UtilityNetworks { get; set; } = [];
    /// <summary>
    /// <b>Kept: read at load by <c>RestoreConsumption</c>.</b> A building's link to a utility network is
    /// building-scoped, like the network it names. Removed by the utility-networks family.
    /// </summary>
    public List<PersistedServiceLink> ServiceLinks { get; set; } = [];
    /// <summary>
    /// <b>Kept: read at load by <c>RestoreConsumption</c>, which rebuilds the store shelves.</b> Per-store component
    /// state no P1 phase claimed. Removed by the inventories-and-nutrition family.
    /// </summary>
    public List<PersistedStoreInventory> StoreInventories { get; set; } = [];
    /// <summary>
    /// <b>Kept: read at load by <c>RestoreConsumption</c>, which rebuilds each genos's nutrition.</b> Per-genos
    /// component state no P1 phase claimed. Removed by the inventories-and-nutrition family.
    /// </summary>
    public List<PersistedNutrition> Nutrition { get; set; } = [];
    public int GroceryCatalogVersion { get; set; } = 1;
    public PersistedImmigration Immigration { get; set; } = new();
    public PersistedFiscal Fiscal { get; set; } = new();
}

public sealed class PersistedSocialEdge
{
    public string FromPlayerId { get; set; } = "";
    public string ToPlayerId { get; set; } = "";
    public Genelife.Social.SocialEdgeKind Kind { get; set; }
    public long SinceTick { get; set; }
    public Genelife.Social.SocialEdgeSource Source { get; set; }
}

public sealed class PersistedSocialRequest
{
    public Guid Id { get; set; }
    public string FromPlayerId { get; set; } = "";
    public string ToPlayerId { get; set; } = "";
    public Genelife.Social.SocialRequestKind Kind { get; set; }
    public Genelife.Social.SocialRequestStatus Status { get; set; }
    public long CreatedTick { get; set; }
    public long ExpiresTick { get; set; }
}

public sealed class PersistedSocialSettings
{
    public string PlayerId { get; set; } = "";
    public bool ShowDisplayName { get; set; } = true;
    public bool AllowNearbyForNonFriends { get; set; } = true;
    public bool FriendsOnlyMessages { get; set; }
}

public sealed class PersistedSocialRestriction
{
    public Guid ActionId { get; set; }
    public string PlayerId { get; set; } = "";
    public long UntilTick { get; set; }
    public bool ChatBlocked { get; set; }
    public bool ActivityBlocked { get; set; }
    public bool InvitationsBlocked { get; set; }
    public string Reason { get; set; } = "";
    public long CreatedTick { get; set; }
}

public sealed class PersistedPlayerRelationshipInvitation
{
    public Guid Id { get; set; }
    public string FromPlayerId { get; set; } = "";
    public string ToPlayerId { get; set; } = "";
    public string Kind { get; set; } = "";
    public string Status { get; set; } = "";
    public long CreatedTick { get; set; }
    public long ExpiresTick { get; set; }
}

public sealed class PersistedGenos
{    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public ulong NetworkId { get; set; }
    public float Hunger { get; set; }
    public float Energy { get; set; }
    public float Hygiene { get; set; }
    public float Bladder { get; set; }
    public string ActionType { get; set; } = string.Empty;
    public float TimeRemaining { get; set; }
    public float X { get; set; }
    public float Y { get; set; }
    public bool HasTilePosition { get; set; }
    public int TileX { get; set; }
    public int TileY { get; set; }
    public float SubTileX { get; set; }
    public float SubTileY { get; set; }
    public bool HasMoveTarget { get; set; }
    public int MoveTargetX { get; set; }
    public int MoveTargetY { get; set; }
    public int MoveFromX { get; set; }
    public int MoveFromY { get; set; }
    public int MoveToX { get; set; }
    public int MoveToY { get; set; }
    public float MoveProgress { get; set; }
    public bool IsLookingForWork { get; set; }
    public long DesiredSalaryCents { get; set; }
    public string? PlayerId { get; set; }

    public int EyeColor { get; set; }
    public int HairColor { get; set; }
    public int Handedness { get; set; }
    public int Morphotype { get; set; }
    public int Aptitude { get; set; }
    public int HeightPotential { get; set; }
    public int Sex { get; set; }
    public int Temperament { get; set; }
    public int SkinTone { get; set; }
    public int FaceShape { get; set; }
    public int AppearanceVersion { get; set; }
    public bool AppearanceMigrated { get; set; }
    public bool TraitsMigrated { get; set; }
    public ulong BirthPregnancyNetworkId { get; set; }
    public long BirthTick { get; set; }

    // v1 compatibility: float units. v2 writes cents.
    public float WalletBalance { get; set; }
    public long WalletBalanceCents { get; set; }

    public bool HasWallet { get; set; }

    public long SavingsBalanceCents { get; set; }
    public long UnmetDemandCents { get; set; }
    public long LastSpendCents { get; set; }
    public long ConsumptionLifetimeCents { get; set; }
    public long PensionEmployeeCents { get; set; }
    public long PensionEmployerCents { get; set; }
    public int PensionCycles { get; set; }

    public ulong EmployerNetworkId { get; set; }
    public ulong OfficeNetworkId { get; set; }
    public string Position { get; set; } = string.Empty;
    public long SalaryCents { get; set; }

    /// <summary>GLF-67: the in-game day this employee was last paid for (at most one wage per day).</summary>
    public long WagePaidDay { get; set; }

    public ulong ClaimCompanyNetworkId { get; set; }
    public long UnpaidGrossCents { get; set; }
    public long UnpaidNetCents { get; set; }
    public long SeveranceCents { get; set; }
    public int ClaimCycles { get; set; }
    public long ClaimFirstTick { get; set; }

    public ulong HouseholdNetworkId { get; set; }
    public ulong HouseholdUnitNetworkId { get; set; }
    public string Tenure { get; set; } = string.Empty;
    public string HousingTier { get; set; } = string.Empty;

    public string Stage { get; set; } = string.Empty;
    public long AgeTicks { get; set; }
    public long StageEnteredTick { get; set; }
    public string StageCause { get; set; } = "AgedUp";
    public long LastAgedTick { get; set; }
    public bool MaxAgeFlagged { get; set; }

    public float SkillProgramming { get; set; }
    public float SkillArt { get; set; }
    public float SkillCooking { get; set; }
    public float SkillMedical { get; set; }
    public float SkillEngineering { get; set; }
    public float SkillSales { get; set; }

    public float HealthValue { get; set; } = 100f;
    public float HealthDeclineRate { get; set; }
    public long HealthLastCareTick { get; set; }
    public int ChronicConditions { get; set; }

    public ulong EnrollmentSchoolNetworkId { get; set; }
    public float EnrollmentAttendance { get; set; } = 1f;
    public int EnrollmentMonths { get; set; }
    public bool IsUnenrolled { get; set; }

    public string Seniority { get; set; } = "Associate";
    public long HiredAtTick { get; set; }
    public float EmploymentAttendance { get; set; } = 1f;
    public float EmploymentPerformance { get; set; } = 0.5f;
    public int EmploymentTenureCycles { get; set; }
    public int EmploymentWarnings { get; set; }
    public int EmploymentShiftsCompleted { get; set; }
    public int EmploymentShiftsExpected { get; set; }
    public int EmploymentInterruptions { get; set; }
    public int EmploymentConsecutiveLowMonths { get; set; }
    public int EmploymentHighPerformanceMonths { get; set; }
    public long EmploymentLastReviewTick { get; set; }

    public ulong WorkOfficeNetworkId { get; set; }
    public bool IsAtWork { get; set; }
    public int ShiftTicksRemaining { get; set; }
    public long LastShiftStartTick { get; set; }
    public long LastShiftEndTick { get; set; }
    public int WorkShiftsCompleted { get; set; }
    public int WorkShiftsInterrupted { get; set; }

    public long RetirementMonthlyCents { get; set; }
    public long RetirementStartedTick { get; set; }
    public bool RetirementReduced { get; set; }
    public bool RetirementMeansTested { get; set; }
    public string RetirementFund { get; set; } = "pension";

    public long UnemploymentStartedTick { get; set; }
    public long UnemploymentBenefitCents { get; set; }
    public int UnemploymentCyclesClaimed { get; set; }
    public int UnemploymentMaxCycles { get; set; }
    public bool UnemploymentEligible { get; set; }
    public int UnemploymentUnpaidCycles { get; set; }

    public bool IsDead { get; set; }
    public long DeathTick { get; set; }
    public string DeathCause { get; set; } = "Other";
}

public sealed class PersistedSchool
{
    public ulong NetworkId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string District { get; set; } = string.Empty;
    public int Capacity { get; set; }
    public float Quality { get; set; } = 0.5f;
    public int Emphasis { get; set; }
    public long MonthlyCostCents { get; set; }
    public ulong OwnerNetworkId { get; set; }
    public int Enrolled { get; set; }
}

public sealed class PersistedPopulationSnapshot
{
    public long Tick { get; set; }
    public int Year { get; set; }
    public int Total { get; set; }
    public int Education { get; set; }
    public int Work { get; set; }
    public int Retirement { get; set; }
    public int Elderly { get; set; }
    public int StudentsEnrolled { get; set; }
    public int GraduatesThisYear { get; set; }
    public int Employed { get; set; }
    public int Unemployed { get; set; }
    public int RetiredThisYear { get; set; }
    public int DeathsThisYear { get; set; }
    public int ArrivalsThisYear { get; set; }
    public decimal AverageAge { get; set; }
    public decimal MedianAge { get; set; }
    public decimal AverageHealth { get; set; }
    public decimal AverageAgeAtDeath { get; set; }
    public decimal LifeExpectancy { get; set; }
    public decimal PensionReplacementRate { get; set; }
    public decimal PensionFundingRatio { get; set; }
    public decimal WorkingAgeShare { get; set; }
    public decimal OldAgeDependencyRatio { get; set; }
    public List<int> PyramidBuckets { get; set; } = [];
    public List<PersistedDeathCauseCount> DeathCauses { get; set; } = [];
    public int BirthsThisYear { get; set; }
    public decimal BirthRate { get; set; }
    public int NaturalChange { get; set; }
    public int NetMigration { get; set; }
    public decimal ReplacementRate { get; set; }
    public int Children { get; set; }
    public int ChildrenUnderSchoolAge { get; set; }
    public decimal AverageHouseholdSize { get; set; }
    public int Orphans { get; set; }
    public int StateCareChildren { get; set; }
    public decimal GuardianCoverage { get; set; }
    public long MinorTrustTotalCents { get; set; }
    public long InheritancePaidCents { get; set; }
    public long TrustReleasedCents { get; set; }
}

public sealed class PersistedDeathCauseCount
{
    public string Cause { get; set; } = string.Empty;
    public int Count { get; set; }
}

public sealed class PersistedMortalityRecord
{
    public long Tick { get; set; }
    public ulong GenosNetworkId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public string Cause { get; set; } = "Other";
    public decimal Wealth { get; set; }
}

public sealed class PersistedEstateRequest
{
    public ulong GenosNetworkId { get; set; }
    public ulong HouseholdNetworkId { get; set; }
    public ulong UnitNetworkId { get; set; }
    public ulong OwnedUnitNetworkId { get; set; }
    public long Tick { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public string Cause { get; set; } = "Other";
    public List<ulong> Heirs { get; set; } = [];
    public decimal HouseholdRentArrears { get; set; }
    public decimal HouseholdUtilityArrears { get; set; }
}

public sealed class PersistedImmigration
{
    public int TargetPopulation { get; set; }
    public bool Enabled { get; set; } = true;
    public int ArrivalsThisYear { get; set; }
    public int ArrivalBudget { get; set; }
    public int Year { get; set; }
    public int CancelledThisYear { get; set; }
    public bool Paused { get; set; }
    public List<PersistedPendingArrival> Pending { get; set; } = [];
}

public sealed class PersistedPendingArrival
{
    public string Name { get; set; } = string.Empty;
    public int Age { get; set; }
    public long QueuedTick { get; set; }
    public long ExpiresTick { get; set; }
    public float SkillProgramming { get; set; }
    public float SkillArt { get; set; }
    public float SkillCooking { get; set; }
    public float SkillMedical { get; set; }
    public float SkillEngineering { get; set; }
    public float SkillSales { get; set; }
}

public sealed class PersistedCompany
{
    public string Name { get; set; } = string.Empty;
    public ulong NetworkId { get; set; }
    public long BalanceCents { get; set; }
    public long ReservedCents { get; set; }
    public long RevenueLastCycleCents { get; set; }
    public long WagesLastCycleCents { get; set; }
    public long CostsLastCycleCents { get; set; }
    public long InterestPaidLastCycleCents { get; set; }
    public long RevenueThisCycleCents { get; set; }
    public long WagesThisCycleCents { get; set; }
    public long CostsThisCycleCents { get; set; }
    public long InterestPaidThisCycleCents { get; set; }
    public long ArrearsCents { get; set; }
    public long TaxArrearsCents { get; set; }
    public long LossCarryForwardCents { get; set; }
    public long LossCarryForwardExpiresAtTick { get; set; }
    /// <summary>
    /// P1g: <c>CompanyAccount.LastProfit</c> and <c>LastTaxPaid</c>. The component has always carried them and the
    /// snapshot never did, so a load came back with both at zero; the company document carries them from
    /// <c>corporate_tax_assessed</c> and the loader passes them through.
    /// </summary>
    public long LastProfitCents { get; set; }

    /// <inheritdoc cref="LastProfitCents"/>
    public long LastTaxPaidCents { get; set; }
    public string Solvency { get; set; } = "Healthy";
    public long StateChangedTick { get; set; }
    public int ArrearsCycles { get; set; }
    public int InsolventCycles { get; set; }
    public bool HiringFrozen { get; set; }
    public bool HasAccount { get; set; }
}

public sealed class PersistedOffice
{
    public ulong NetworkId { get; set; }
    public ulong CompanyNetworkId { get; set; }
    public string Name { get; set; } = string.Empty;
    public int Capacity { get; set; }
    public long OperatingCostCents { get; set; }
    public int SeatsUsed { get; set; }
    public bool IsClosed { get; set; }
}

public sealed class PersistedPosting
{
    public ulong NetworkId { get; set; }
    public ulong CompanyNetworkId { get; set; }
    public ulong OfficeNetworkId { get; set; }
    public string Position { get; set; } = string.Empty;
    public long SalaryCents { get; set; }
    public int Requirements { get; set; }
    public int OpenSeats { get; set; }
    public int TotalSeats { get; set; }
    public long PostedAtTick { get; set; }
    public bool IsClosed { get; set; }
}

public sealed class PersistedApplication
{
    /// <summary>
    /// P1g: the application's own identity, which is what its document and its facts are keyed by. Since P2 this row
    /// is only the loader's hand-over to the restore (<see cref="LoadedEntityState"/>); the save carries no
    /// application.
    /// </summary>
    public Guid Id { get; set; }
    public ulong ApplicantNetworkId { get; set; }
    public ulong PostingNetworkId { get; set; }
    public ulong CompanyNetworkId { get; set; }
    public string Position { get; set; } = string.Empty;
    public string Status { get; set; } = "Pending";
    public float MatchScore { get; set; }
    public DateTime ApplicationDate { get; set; }
    public long CreatedTick { get; set; }
}

public sealed class PersistedLoan
{
    public ulong LoanId { get; set; }
    public ulong CompanyNetworkId { get; set; }
    public long PrincipalCents { get; set; }
    public long OutstandingCents { get; set; }
    public decimal AnnualRate { get; set; }
    public int TermCycles { get; set; }
    public int CyclesRemaining { get; set; }
    public long PaymentPerCycleCents { get; set; }
    public string State { get; set; } = "Active";
    public int MissedPayments { get; set; }
    public long IssuedAtTick { get; set; }
}

public sealed class PersistedPendingRevenue
{
    public ulong CompanyNetworkId { get; set; }
    public ulong GenosNetworkId { get; set; }
    public string Category { get; set; } = string.Empty;
    public long AmountCents { get; set; }
    public long Tick { get; set; }
}

public sealed class PersistedEconomySnapshot
{
    public long Tick { get; set; }
    public int Year { get; set; }
    public long HouseholdCashCents { get; set; }
    public long HouseholdSavingsCents { get; set; }
    public long CompanyCashCents { get; set; }
    public long CompanyDebtCents { get; set; }
    public long PensionFundCents { get; set; }
    public long GovernmentFundCents { get; set; }
    public long BankFundsCents { get; set; }
    public long TotalMoneySupplyCents { get; set; }
    public long WagesPaidCents { get; set; }
    public long RevenueCents { get; set; }
    public long TaxCents { get; set; }
    public long BasicIncomeCents { get; set; }
    public long ArrearsCents { get; set; }
    public decimal UnemploymentRate { get; set; }
    public decimal VacancyRate { get; set; }
    public decimal WageShare { get; set; }
    public decimal ProfitShare { get; set; }
    public decimal Gini { get; set; }
    public int HomelessHouseholds { get; set; }
    public int BankruptCompanies { get; set; }
    public decimal CompanyFailureRate { get; set; }
}

public sealed class PersistedFiscal
{
    public long GovernmentBalanceCents { get; set; }
    public long IncomeTaxCollectedCents { get; set; }
    public long CorporateTaxCollectedCents { get; set; }
    public long BenefitsPaidCents { get; set; }
    public long OfficeCostsCollectedCents { get; set; }
    public long PensionBalanceCents { get; set; }
    public long PensionContributionsCents { get; set; }
    public long BankBalanceCents { get; set; }
    public long BankInterestPoolCents { get; set; }
    public long WagesPaidThisYearCents { get; set; }
    public long RevenueThisYearCents { get; set; }
    public long TaxThisYearCents { get; set; }
    public long BasicIncomeThisYearCents { get; set; }
    public long ConsumptionThisYearCents { get; set; }
    public int CompaniesFailedThisYear { get; set; }
}

public sealed class PersistedProperty
{
    public ulong NetworkId { get; set; }
    public ulong OwnerNetworkId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string District { get; set; } = string.Empty;
    public int UnitCount { get; set; }
    public float Condition { get; set; }
    public float Neighbourhood { get; set; }
    public long MonthlyUpkeepCents { get; set; }
    public bool IsShelter { get; set; }
}

public sealed class PersistedHousingUnit
{
    public ulong NetworkId { get; set; }
    public ulong PropertyNetworkId { get; set; }
    public string UnitNumber { get; set; } = string.Empty;
    public string Tier { get; set; } = "Basic";
    public int Capacity { get; set; }
    public long BaseRentCents { get; set; }
    public float Condition { get; set; }
    public bool IsVacant { get; set; }
    public ulong OwnerNetworkId { get; set; }
    public long PurchasePriceCents { get; set; }
    public int OccupantCount { get; set; }
    public bool IsCondemned { get; set; }

    /// <summary>
    /// P1e: the unit is in the arrival reserve (the <c>HeldForArrival</c> marker). The loader sets it from the
    /// unit's document and <c>RestoreHousing</c> adds the component; it is a transport field of the load, not a
    /// value the snapshot is read for.
    /// </summary>
    public bool IsHeldForArrival { get; set; }
}

public sealed class PersistedHousehold
{
    public ulong NetworkId { get; set; }
    public ulong HeadNetworkId { get; set; }
    public ulong UnitNetworkId { get; set; }
    public string Tenure { get; set; } = "Renter";
    public long MonthlyRentCents { get; set; }
    public long MoveInTick { get; set; }
    public int ArrearsCycles { get; set; }
    public long RentArrearsCents { get; set; }
    public long UtilityArrearsCents { get; set; }
    public long DebtCents { get; set; }
    public long LastRentTick { get; set; }
    public long LastUtilityTick { get; set; }
    public int NoticeStage { get; set; }
    public long NoticeStartedTick { get; set; }
    public long CureDeadlineTick { get; set; }
    public long LastMoveTick { get; set; }
    public int OverburdenMonths { get; set; }
    public bool NoUtilities { get; set; }
    public int MemberCount { get; set; }
}

public sealed class PersistedHouseholdMember
{
    public ulong GenosNetworkId { get; set; }
    public ulong HouseholdNetworkId { get; set; }
    public string Role { get; set; } = string.Empty;
}

public sealed class PersistedRelationship
{
    public ulong NetworkId { get; set; }
    public ulong FromGenosNetworkId { get; set; }
    public ulong ToGenosNetworkId { get; set; }
    public string Kind { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public long SinceTick { get; set; }
    public long? EndedTick { get; set; }
}

public sealed class PersistedStateCare
{
    public ulong ChildNetworkId { get; set; }
    public long SinceTick { get; set; }
    public long MonthlyCostCents { get; set; }
}

public sealed class PersistedConstructionProject
{
    public ulong ProjectId { get; set; }
    public ulong DeveloperNetworkId { get; set; }
    public string District { get; set; } = string.Empty;
    public string Tier { get; set; } = "Basic";
    public int Units { get; set; }
    public long CostCents { get; set; }
    public long PaidToDateCents { get; set; }
    public int MonthsRemaining { get; set; }
    public int TotalMonths { get; set; }
    public long StartedAtTick { get; set; }
}

public sealed class PersistedHousingMarket
{
    public decimal Index { get; set; } = 1m;
    public long LastUpdatedTick { get; set; }
    public int EvictionsThisYear { get; set; }
    public int MovesThisYear { get; set; }
    public int CompletionsThisYear { get; set; }
    public long RentCollectedThisMonthCents { get; set; }
    public long UtilityCollectedThisMonthCents { get; set; }
    public long UpkeepPaidThisMonthCents { get; set; }
    public long RentCollectedThisYearCents { get; set; }
    public long UtilityCollectedThisYearCents { get; set; }
    public long UpkeepPaidThisYearCents { get; set; }
    public List<PersistedDistrict> Districts { get; set; } = [];
}

public sealed class PersistedDistrict
{
    public string Name { get; set; } = string.Empty;
    public int Capacity { get; set; }
    public int Units { get; set; }
}

public sealed class PersistedHousingSnapshot
{
    public long Tick { get; set; }
    public int Year { get; set; }
    public int Properties { get; set; }
    public int Units { get; set; }
    public int OccupiedUnits { get; set; }
    public int VacantUnits { get; set; }
    public int ShelterBeds { get; set; }
    public int ShelteredHouseholds { get; set; }
    public int HomelessHouseholds { get; set; }
    public int OvercrowdedUnits { get; set; }
    public int UnitsBelowCondition { get; set; }
    public decimal VacancyRate { get; set; }
    public decimal RentIndex { get; set; }
    public long RentRollCents { get; set; }
    public long RentCollectedCents { get; set; }
    public long RentArrearsCents { get; set; }
    public long UtilityArrearsCents { get; set; }
    public long UpkeepPaidCents { get; set; }
    public int EvictionsThisYear { get; set; }
    public int ConstructionUnits { get; set; }
    public decimal MedianRentBurden { get; set; }
    public decimal ShelterOccupancy { get; set; }
}

/// <summary>
/// The world half of a save (<c>docs/plans/worldgen-rewrite/README.md</c> §4 P4).
///
/// <para>
/// <b>The spec plus the edits — never the tiles.</b> The world's identity and generation parameters are
/// written explicitly (<see cref="Spec"/>), the generator that produced it is named
/// (<see cref="GeneratorVersion"/>, <see cref="PassManifest"/>), and the chunk store's mutable state is
/// appended additively (<see cref="EditRevision"/>, <see cref="ChunkRevisions"/>,
/// <see cref="BakedChunks"/>, <see cref="Journal"/>) — only what was edited, so a save stays
/// proportional to change, not to <c>Width × Height</c>.
/// </para>
///
/// <para>
/// <see cref="CanonicalSignature"/> is now a <b>check</b>, not the source of truth: a restore rebuilds
/// the world from <see cref="Spec"/> and verifies the recomputed signature matches this one, naming the
/// field that moved when it does not. <see cref="SpecFieldDigests"/> is what makes that naming possible
/// without trusting a single hash.
/// </para>
/// </summary>
public sealed class PersistedMap
{
    public string MapId { get; set; } = "world";

    /// <summary>
    /// The <b>layout</b> version (<c>WorldMap.Version</c>): bumped whenever a building is placed. It is
    /// not part of the world's identity and must not be confused with <see cref="SpecVersion"/>.
    /// </summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// The <c>MapOptions.Version</c> the world was generated with — the version that is part of
    /// <see cref="CanonicalSignature"/>. Persisted separately because the layout version moves as the
    /// world is built on: a world whose layout is at 5 still has spec version 1, and the signature is
    /// only reproducible from the spec.
    /// </summary>
    public int SpecVersion { get; set; }

    public int Seed { get; set; } = 1;
    public int Width { get; set; } = Genelife.Map.MapOptions.Default.Width;
    public int Height { get; set; } = Genelife.Map.MapOptions.Default.Height;
    public float TileSize { get; set; } = 1f;

    /// <summary>
    /// The legacy, structurally-typed generation options. Kept so a schema-18 payload deserialises and
    /// migrates; <b>a schema-19 restore never reads it</b> — it reads <see cref="Spec"/>, where every
    /// field is its own named value and a partial payload cannot silently become
    /// <c>MapGenerationOptions.Default</c>.
    /// </summary>
    public Genelife.Map.MapGenerationOptions? GenerationOptions { get; set; }

    /// <summary>The explicit generation spec. Required from schema 19 on.</summary>
    public PersistedMapSpec? Spec { get; set; }

    /// <summary>
    /// The generator version that produced this world (<c>MapGenerator.GeneratorVersion</c>). A save whose
    /// version differs from the running build is <b>refused</b>, not migrated at read time: one world
    /// carries one generator (PO ruling — no dual-version seam).
    /// </summary>
    public int GeneratorVersion { get; set; }

    /// <summary>
    /// The ordered pass manifest that produced this world (<c>MapGenerator.ComputePassManifest()</c>).
    /// Checked with <see cref="GeneratorVersion"/>; see there.
    /// </summary>
    public string PassManifest { get; set; } = string.Empty;

    /// <summary>The spec hash every client caches on and every save carries. A check, not the truth.</summary>
    public string CanonicalSignature { get; set; } = string.Empty;

    /// <summary>
    /// Per-field digests of the canonical spec (field → 16 hex chars). A restore recomputes each and
    /// names the fields whose digest moved when the signature cannot be reproduced, so a partial or
    /// hand-edited spec fails loudly instead of silently regenerating a different world.
    /// </summary>
    public Dictionary<string, string> SpecFieldDigests { get; set; } = new(StringComparer.Ordinal);

    /// <summary>The world's single monotonic edit counter at save time; 0 = no edit ever applied.</summary>
    public int EditRevision { get; set; }

    /// <summary>
    /// The save's <b>pointer</b> to its stored tile plane (schema 21, P1): the world identity, the plane's
    /// encoding version, the extent it must decode to and the SHA-256 of its payload — <b>never the
    /// bytes</b>. The plane itself is one row per world identity in the <c>map_planes</c> table, written
    /// when the ground is created or changes and read only at boot
    /// (<see cref="MapPlaneCodec"/>, <see cref="IMapPlaneStore"/>).
    ///
    /// <para>
    /// Required from schema 21 on: a save that cannot name a plane, or whose plane fails identity, digest
    /// or dimensions, is <b>refused</b> (<see cref="MapPlaneRefusedException"/>) instead of regenerating
    /// one — a boot that invents a different world is worse than a boot that refuses.
    /// </para>
    /// </summary>
    public MapPlaneReference? Plane { get; set; }

    /// <summary>Only the chunks whose revision is non-zero — never a dense chunk grid.</summary>
    public List<PersistedChunkRevision> ChunkRevisions { get; set; } = [];

    /// <summary>Every baked chunk's canonical <c>ChunkRecord.Bytes</c>, base64.</summary>
    public List<PersistedBakedChunk> BakedChunks { get; set; } = [];

    /// <summary>The un-baked deltas, grouped per chunk, in append order within the chunk.</summary>
    public List<PersistedJournalChunk> Journal { get; set; } = [];
}

/// <summary>
/// Every <see cref="Genelife.Map.MapGenerationOptions"/> field as its <b>own named value</b> — the card's
/// explicit-spec rule. There is deliberately no nullable options object here: a payload missing a field
/// leaves that C# property at its type default (0 / 0f), and the spec-field digests then refuse the
/// restore, naming the field, rather than falling back to <c>MapGenerationOptions.Default</c>.
/// </summary>
public sealed class PersistedMapSpec
{
    public int RoadSpacing { get; set; }
    public int BlockPadding { get; set; }
    public float WaterFraction { get; set; }
    public int MinLotTiles { get; set; }
    public int ZoneCellSize { get; set; }
    public int ParkPercent { get; set; }
    public int CommercialPercent { get; set; }
    public int CivicPercent { get; set; }
    public int EducationPercent { get; set; }
    public int MixedPercent { get; set; }
    public int ResidentialPercent { get; set; }
    public int IndustrialPercent { get; set; }
    public int WildernessPercent { get; set; }
    public float RingJitter { get; set; }
    public float CoreRadius { get; set; }
    public float ResidentialRadius { get; set; }
    public float IndustrialRadius { get; set; }
    public int IndustrialSpacingMultiplier { get; set; }
    public int ArterialCount { get; set; }
    public int CollectorRings { get; set; }
    public int OuterAnchorCount { get; set; }
    public float LaneWaterPenalty { get; set; }

    /// <summary>Writes every generation option explicitly. The one place the spec is captured.</summary>
    public static PersistedMapSpec From(Genelife.Map.MapGenerationOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        return new PersistedMapSpec
        {
            RoadSpacing = options.RoadSpacing,
            BlockPadding = options.BlockPadding,
            WaterFraction = options.WaterFraction,
            MinLotTiles = options.MinLotTiles,
            ZoneCellSize = options.ZoneCellSize,
            ParkPercent = options.ParkPercent,
            CommercialPercent = options.CommercialPercent,
            CivicPercent = options.CivicPercent,
            EducationPercent = options.EducationPercent,
            MixedPercent = options.MixedPercent,
            ResidentialPercent = options.ResidentialPercent,
            IndustrialPercent = options.IndustrialPercent,
            WildernessPercent = options.WildernessPercent,
            RingJitter = options.RingJitter,
            CoreRadius = options.CoreRadius,
            ResidentialRadius = options.ResidentialRadius,
            IndustrialRadius = options.IndustrialRadius,
            IndustrialSpacingMultiplier = options.IndustrialSpacingMultiplier,
            ArterialCount = options.ArterialCount,
            CollectorRings = options.CollectorRings,
            OuterAnchorCount = options.OuterAnchorCount,
            LaneWaterPenalty = options.LaneWaterPenalty
        };
    }

    /// <summary>Rebuilds the generation options from the persisted values, field for field.</summary>
    public Genelife.Map.MapGenerationOptions ToOptions() => new()
    {
        RoadSpacing = RoadSpacing,
        BlockPadding = BlockPadding,
        WaterFraction = WaterFraction,
        MinLotTiles = MinLotTiles,
        ZoneCellSize = ZoneCellSize,
        ParkPercent = ParkPercent,
        CommercialPercent = CommercialPercent,
        CivicPercent = CivicPercent,
        EducationPercent = EducationPercent,
        MixedPercent = MixedPercent,
        ResidentialPercent = ResidentialPercent,
        IndustrialPercent = IndustrialPercent,
        WildernessPercent = WildernessPercent,
        RingJitter = RingJitter,
        CoreRadius = CoreRadius,
        ResidentialRadius = ResidentialRadius,
        IndustrialRadius = IndustrialRadius,
        IndustrialSpacingMultiplier = IndustrialSpacingMultiplier,
        ArterialCount = ArterialCount,
        CollectorRings = CollectorRings,
        OuterAnchorCount = OuterAnchorCount,
        LaneWaterPenalty = LaneWaterPenalty
    };
}

/// <summary>
/// One non-zero per-chunk revision. Chunks at revision 0 are simply absent.
///
/// <para>
/// Property names are shortened on the wire (<c>[JsonPropertyName]</c>) because a save can hold
/// hundreds of thousands of these records: "revision" repeated 250k times is megabytes of key text, not
/// data. This is not compression — the values stay plain JSON — it is the field name the format pays for
/// once per record instead of every byte of it.
/// </para>
/// </summary>
public sealed class PersistedChunkRevision
{
    [System.Text.Json.Serialization.JsonPropertyName("x")] public int Cx { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("y")] public int Cy { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("r")] public int Revision { get; set; }
}

/// <summary>
/// One baked chunk: its canonical <c>ChunkRecord</c> bytes, base64 — the consolidated palette +
/// bit-packed tiles, not a second encoding. P4 writes these verbatim.
/// </summary>
public sealed class PersistedBakedChunk
{
    [System.Text.Json.Serialization.JsonPropertyName("x")] public int Cx { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("y")] public int Cy { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("b")] public string Bytes { get; set; } = string.Empty;
}

/// <summary>One chunk's un-baked journal segment, in append order.</summary>
public sealed class PersistedJournalChunk
{
    [System.Text.Json.Serialization.JsonPropertyName("x")] public int Cx { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("y")] public int Cy { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("d")] public List<PersistedTileDelta> Deltas { get; set; } = [];
}

/// <summary>
/// One journal delta exactly as P1 holds it: the chunk-local index, the authoritative value, the intent
/// recorded beside it and the revision it was appended under.
/// </summary>
public sealed class PersistedTileDelta
{
    /// <summary>Chunk-local tile index — <c>(y &amp; 63) * 64 + (x &amp; 63)</c>, never a world index.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("i")] public ushort TileIndex { get; set; }

    /// <summary>The tile's authoritative value (the byte of <c>TileFlags</c>).</summary>
    [System.Text.Json.Serialization.JsonPropertyName("v")] public byte Value { get; set; }

    /// <summary>The append revision this delta was recorded under.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("r")] public int Revision { get; set; }

    /// <summary>What the edit meant (P3's <c>TileEditKind</c>). Persisted; undo is still not built.</summary>
    [System.Text.Json.Serialization.JsonPropertyName("k")] public Genelife.Map.Store.TileEditKind IntentKind { get; set; }

    [System.Text.Json.Serialization.JsonPropertyName("a")] public short IntentParameter0 { get; set; }
    [System.Text.Json.Serialization.JsonPropertyName("b")] public short IntentParameter1 { get; set; }
}

public sealed class PersistedPlacement
{
    public ulong NetworkId { get; set; }
    public string Kind { get; set; } = "Residential";
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public int EntryX { get; set; }
    public int EntryY { get; set; }
    public int Rotation { get; set; }
}


public sealed class PersistedTrust
{
    public ulong NetworkId { get; set; }
    public ulong BeneficiaryNetworkId { get; set; }
    public ulong GuardianNetworkId { get; set; }
    public long BalanceCents { get; set; }
    public long CreatedTick { get; set; }
    public long ReleaseAgeTicks { get; set; }
    public ulong SourceGenosNetworkId { get; set; }
}

public sealed class PersistedPregnancy
{
    public ulong NetworkId { get; set; }
    public ulong CarryingParentNetworkId { get; set; }
    public ulong OtherParentNetworkId { get; set; }
    public long ConceivedTick { get; set; }
    public long DueTick { get; set; }
    public int RiskBasisPoints { get; set; }
    public int HealthAtConception { get; set; }
    public string Status { get; set; } = string.Empty;
    public string Source { get; set; } = string.Empty;
    public long LastProgressTick { get; set; }
    public int ChildrenExpected { get; set; }
    public int Complications { get; set; }
    public long CarePaidCents { get; set; }
    public long CareArrearsCents { get; set; }
    public int CareMonths { get; set; }
    public int MissedCareMonths { get; set; }
    public long ResolvedTick { get; set; }
}


public sealed class PersistedPlayerProfile
{
    public string PlayerId { get; set; } = string.Empty;
    public ulong GenosNetworkId { get; set; }
    public string ContinuationPolicy { get; set; } = "Respawn";
    public bool AwaitingContinuation { get; set; }
    public bool Observer { get; set; }
    public long CreatedTick { get; set; }
    public long LastActionTick { get; set; }
    public long LastSequence { get; set; }
    public string? LastGenosName { get; set; }
    public int LastGenosAge { get; set; }
    public Genelife.Components.Gen.Traits? LastGenosTraits { get; set; }
    public ulong LastGenosHouseholdNetworkId { get; set; }
    public long LastGenosDeathTick { get; set; }
    public ulong PendingRespawnGenosNetworkId { get; set; }
}

public sealed class PersistedPlayerLife
{
    public ulong GenosNetworkId { get; set; }
    public ulong HouseholdNetworkId { get; set; }
    public ulong UnitNetworkId { get; set; }
    public long LeaseStartTick { get; set; }
    public long DepositCents { get; set; }
    public bool LeaseActive { get; set; }
    public bool HasEmployment { get; set; }
    public ulong EmploymentOfficeNetworkId { get; set; }
    public long HiredTick { get; set; }
    public long LastAttendedTick { get; set; }
    public int ConsecutiveMissedShifts { get; set; }
    public string EmploymentSource { get; set; } = "PlayerApplied";
    public bool AttendedThisMonth { get; set; }
    public int FoodUnits { get; set; }
    public int HouseholdGoods { get; set; }
    public long LastPurchaseTick { get; set; }
    public Guid JobOfferId { get; set; }
    public ulong JobOfferPostingNetworkId { get; set; }
    public ulong JobOfferOfficeNetworkId { get; set; }
    public string JobOfferPosition { get; set; } = string.Empty;
    public long JobOfferSalaryCents { get; set; }
    public long JobOfferCreatedTick { get; set; }
    public long JobOfferExpiresTick { get; set; }
    public Guid LeaseOfferId { get; set; }
    public ulong LeaseOfferUnitNetworkId { get; set; }
    public ulong LeaseOfferPropertyNetworkId { get; set; }
    public long LeaseOfferRentCents { get; set; }
    public long LeaseOfferCreatedTick { get; set; }
    public long LeaseOfferExpiresTick { get; set; }
}

public sealed class PersistedFamilyInvitation
{
    public ulong NetworkId { get; set; }
    public Guid Id { get; set; }
    public ulong FromGenosNetworkId { get; set; }
    public ulong ToGenosNetworkId { get; set; }
    public string Kind { get; set; } = "Partnership";
    public string Status { get; set; } = "Pending";
    public long CreatedTick { get; set; }
    public long ExpiresTick { get; set; }
}


public sealed class PersistedUtilityNetwork
{
    public ulong NetworkId { get; set; }
    public string Service { get; set; } = "Water";
    public int Production { get; set; }
    public int Capacity { get; set; }
    public int Load { get; set; }
    public int Reserve { get; set; }
    public string State { get; set; } = "Normal";
}

public sealed class PersistedServiceLink
{
    public ulong NetworkId { get; set; }
    public ulong BuildingNetworkId { get; set; }
    public ulong UtilityNetworkId { get; set; }
    public string Service { get; set; } = "Water";
    public int Demand { get; set; }
    public bool Connected { get; set; }
    public int Priority { get; set; }
}

public sealed class PersistedHouseholdMeter
{
    public ulong HouseholdNetworkId { get; set; }
    public int WaterUsage { get; set; }
    public int ElectricityUsage { get; set; }
    public string WaterLevel { get; set; } = "Full";
    public string ElectricityLevel { get; set; } = "Full";
    public long ArrearsCents { get; set; }
    public long LastReadingTick { get; set; }
    public int ConsecutivePoorMonths { get; set; }
    public long LastCutOffTick { get; set; }
}

public sealed class PersistedStoreInventory
{
    public ulong NetworkId { get; set; }
    public ulong StoreNetworkId { get; set; }
    public int ItemIndex { get; set; }
    public int Stock { get; set; }
    public long CurrentPriceCents { get; set; }
    public long LastRestockTick { get; set; }
}

public sealed class PersistedNutrition
{
    public ulong GenosNetworkId { get; set; }
    public int Balance { get; set; }
    public int ConsecutivePoorDays { get; set; }
    public long LastMealTick { get; set; }
}
