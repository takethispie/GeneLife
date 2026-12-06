using Genelife.Api.Persistence;

namespace Genelife.Api.Services;

/// <summary>
/// Where a loaded component's value comes from.
/// </summary>
public enum LoadCarrier
{
    /// <summary>
    /// A projection document the inline projections maintain from facts — and, for the volatile
    /// components, from the 600-tick checkpoint.
    /// </summary>
    Document,

    /// <summary>
    /// The world snapshot's entity collection. Every one of these is a P2 debt: the blob stops carrying
    /// entity state there, and a component still reading it will make the load refuse instead of coming
    /// back as a default.
    /// </summary>
    Snapshot,

    /// <summary>
    /// Nothing is stored for it: the loader derives it at load from the components and documents around it, and
    /// the same derivation runs on every restore anyway (<c>HousingRegistry.Rebuild</c> for the housing index
    /// and the counts it owns). Declared so a derived value is a stated choice rather than a column nobody
    /// remembers writing.
    /// </summary>
    Derived,
}

/// <summary>One component the ECS entity must have, and what is supposed to produce it.</summary>
public sealed record ComponentLoad(string Component, LoadCarrier Carrier, string CarrierName);

/// <summary>
/// One entity type the loader produces: the document it reads, the snapshot collection that still stands
/// in for it, and every component it must produce.
/// </summary>
public sealed record EntityLoadCoverage(
    string Entity,
    string? Document,
    string? SnapshotCollection,
    IReadOnlyList<ComponentLoad> Components,
    string? Note);

/// <summary>
/// <b>The coverage enumeration</b> (P1b, <c>docs/plans/event-sourced-world-state.md</c> §3.4). Every entity
/// type the world needs, the document it is loaded from, and the components a load must produce.
///
/// <para>
/// <b>Why it lives here.</b> §3.4: "the enumeration lives in the loader, beside the code that reads it".
/// A component added to the world has exactly one place to be declared, and a load that cannot produce a
/// declared component refuses (see <see cref="WorldRestoreService"/>), naming the component and the
/// entity, rather than assembling an entity with a default.
/// </para>
///
/// <para>
/// <b>What is still snapshot-sourced, and why</b> — each <see cref="EntityLoadCoverage.Note"/> says it:
/// the document does not exist yet (P2), or the facts that exist do not cover the fields the ECS entity
/// needs (debt, arrears, last-paid ticks are engine-internal values no fact states), so a document would
/// need a checkpoint extension of its own. Those are the honest gaps, not an oversight: the loader is
/// wired and guarded for the types it produces, and the rest are declared so P2 cannot move them
/// silently.
/// </para>
/// </summary>
public static class WorldLoadCoverage
{
    private static ComponentLoad Document(string component, string document) =>
        new(component, LoadCarrier.Document, document);

    private static ComponentLoad Checkpoint(string component) =>
        new(component, LoadCarrier.Document, "GenosDocument (600-tick checkpoint)");

    private static ComponentLoad Snapshot(string component, string collection) =>
        new(component, LoadCarrier.Snapshot, collection);

    private static ComponentLoad Derived(string component, string from) =>
        new(component, LoadCarrier.Derived, from);

    /// <summary>Every entity type the world loads, in the order the loader reads them.</summary>
    public static IReadOnlyList<EntityLoadCoverage> Entities { get; } =
    [
        new EntityLoadCoverage(
            "genos",
            "GenosDocument",
            "PersistedWorldState.Genoses (written, NOT read since P1c)",
            [
                Document("NetworkId", "GenosDocument (genos_created)"),
                Document("GenName", "GenosDocument (genos_created)"),
                Document("Alive", "GenosDocument (genos_died; absent means alive)"),
                Checkpoint("Needs"),
                Checkpoint("CurrentAction"),
                Checkpoint("Location"),
                Checkpoint("TilePosition"),
                Checkpoint("MoveTarget"),
                Checkpoint("MovementState"),
                Checkpoint("WorkSchedule"),
                Document("Traits", "GenosDocument (genos_created / birth_recorded trait payload)"),
                Document("Health", "GenosDocument (health_declined / health_restored / medical_care_purchased)"),
                Document("Lifecycle", "GenosDocument (genos_aged / life_stage_changed / max_age_reached)"),
                Document("SkillProfile", "GenosDocument (schooling_recorded)"),
                Document("Enrollment", "GenosDocument (student_enrolled / student_unenrolled / schooling_recorded)"),
                Document("Wallet", "GenosDocument (ledger_entry_recorded — a fold of transfers)"),
                Document("SavingsAccount", "GenosDocument (savings_deposited / savings_withdrawn / savings_interest_paid)"),
                Document("ConsumptionState", "GenosDocument (consumption_recorded)"),
                Document("PensionAccount", "GenosDocument (pension_accrued)"),
                Document("PlayerControlled", "GenosDocument (player column, refreshed by the world save)"),
                Document("Employee", "GenosDocument (employee_hired / promotion_granted / demotion_applied / salary_adjusted / employee_fired / employee_resigned)"),
                Document("EmploymentRecord", "GenosDocument (attendance_recorded / performance_review / employee_warned)"),
                Document("WageClaim", "GenosDocument (wages_deferred / wage_arrears_settled / employee_fired severance)"),
                Document("RetirementIncome", "GenosDocument (retired / pension_reduced)"),
                Document("UnemploymentRecord", "GenosDocument (unemployment_started / benefit_paid / benefit_exhausted / unemployment_ended)"),
                Document("JobSeeker", "GenosDocument (job_search_state_changed / student_graduated)"),
                Document("BirthRecord", "GenosDocument (birth_recorded)"),
            ],
            "P1c: every genos component is produced by GenosDocument and the 600-tick checkpoint, and the " +
            "loader reads no genos field from the world snapshot — the blob's genoses collection is still " +
            "written (P2 removes it) but is no longer read at load. Two components that used to be declared " +
            "here are the household family's, not the genos's: HouseholdMember and Residence are restored by " +
            "RestoreHousing from the household documents' member lists (P1d), and no load path reads them off " +
            "the genos record (see the household-membership entry). A document whose creation fact " +
            "predates P1c carries TraitsMigrated = false and is loaded by the restore's deterministic " +
            "migration path, counted in the load notes rather than silently defaulted."),

        new EntityLoadCoverage(
            "company",
            "CompanyDocument",
            "PersistedWorldState.Companies (written, NOT read since P1g)",
            [
                Document("NetworkId", "CompanyDocument (company_created)"),
                Document("CompanyName", "CompanyDocument (company_created)"),
                Document("CompanyAccount", "CompanyDocument (company_created opening balance; payroll_cycle_completed / payroll_shortfall / wage_arrears_settled; company_revenue_booked / company_revenue_settled; office_cost_charged; loan_payment_made; corporate_tax_assessed; company_solvency_assessed; company_liquidated)"),
                Derived("CompanyAccount.Balance", "a fold of the ledger_entry_recorded legs the company is a party to, plus the opening balance company_created states (the seeded capital's leg is written before the company exists)"),
                Document("Office", "OfficeDocument (office_created / office_updated / office_closed) — see the office entry"),
                Document("Employee", "GenosDocument (employee_hired / promotion_granted / demotion_applied / salary_adjusted / employee_fired / employee_resigned) — the employee component is the genos's, not the company's; see the genos entry"),
                Document("Loan", "LoanDocument (loan_issued / loan_payment_made / loan_payment_missed / loan_defaulted) — see the loan entry"),
                Snapshot("PendingRevenue", "PersistedWorldState.PendingRevenue — COMPANY-scoped and kept in the snapshot on purpose; see the note"),
            ],
            "P1g: every company component is produced by CompanyDocument and the facts its projection folds, and " +
            "the loader reads no company field from the world snapshot — the blob's companies collection is still " +
            "written (P2 removes it) but is no longer read at load. The account is the family's hard half and it is " +
            "folded two ways: the BALANCE is a fold of ledger legs (CompanyAccountService is the single mutation " +
            "point and writes a ledger entry for every debit and credit, and FinanceLedger.Sink emits it), and the " +
            "cycle figures are deltas from the facts that carry the amount plus after-values from the two facts that " +
            "recompute rather than add (payroll_cycle_completed sets the payroll reserve; corporate_tax_assessed rolls " +
            "the cycle and states every counter it moved). The solvency state had NO fact at all before this phase — " +
            "CompanySolvencySystem moved a company between Healthy, Tight, Arrears, Insolvent and Bankrupt every " +
            "cycle and emitted only the restructure and liquidation it occasionally performed — which is why " +
            "company_solvency_assessed exists. PendingRevenue is the one collection still read from the snapshot, and " +
            "it is stated rather than hidden: it is COMPANY-scoped (EconomyContext keys it by company) but it is a " +
            "transient per-company buffer of consumer demand that CompanyRevenueSystem empties every pay cycle, so " +
            "event-sourcing it would add one fact per purchase to state something the next cycle deletes (a P2 debt)."),

        new EntityLoadCoverage(
            "household",
            "HouseholdDocument",
            "PersistedWorldState.Households (written, NOT read since P1d)",
            [
                Document("NetworkId", "HouseholdDocument (household_formed)"),
                Document("HouseholdHead", "HouseholdDocument (household_formed / household_head_changed / household_member_joined)"),
                Document("Tenancy", "HouseholdDocument (tenancy_started / household_relocated / household_moved / tenant_evicted / household_homeless)"),
                Document("Rent", "HouseholdDocument (tenancy_started / household_rent_adjusted)"),
                Document("Arrears", "HouseholdDocument (rent_paid / rent_missed / late_fee_applied / rent_arrears_cleared / utility_bill_paid / utility_arrears_recorded / player_arrears_paid / household_arrears_settled / tenancy_started / tenant_evicted)"),
                Document("EvictionNotice", "HouseholdDocument (tenant_notice_issued / rent_arrears_cleared / tenancy_started / tenant_evicted)"),
                Document("HouseholdDebt", "HouseholdDocument (tenant_evicted — the moving fee pooled cash could not cover)"),
                Document("UtilitiesState", "HouseholdDocument (utility_bill_paid / utility_arrears_recorded / tenant_evicted)"),
                Document("HouseholdMoveState", "HouseholdDocument (tenancy_started / household_moved / household_overburden_recorded)"),
                Document("HouseholdMemberCount", "HouseholdDocument (its member list: household_member_joined / household_member_left / child_born)"),
            ],
            "P1d: every household component is produced by HouseholdDocument and the facts its projection folds, " +
            "and the loader reads no household field from the world snapshot — the blob's households collection " +
            "is still written (P2 removes it) but is no longer read at load. HouseholdMemberCount is derived " +
            "from the document's member list, which is the same list HouseholdRegistry.MemberCount counts. " +
            "P1e resolved the two halves P1d left here: the unit's rent tier is a HousingUnitDocument column " +
            "(housing_unit_built / housing_unit_updated) and HouseholdMeter has its own document — see the " +
            "household-meter entry. The household's own UtilityArrears and NoUtilities stay folded from the " +
            "utility facts, and UtilityConsumptionSystem re-syncs the household's arrears from the meter every " +
            "month, as it always did."),

        new EntityLoadCoverage(
            "household membership",
            "HouseholdDocument (its member list)",
            "PersistedWorldState.HouseholdMembers (written, NOT read since P1d)",
            [
                Document("HouseholdMember", "HouseholdDocument member list (household_member_joined / child_born / household_head_changed / household_member_left)"),
                Document("Residence", "HouseholdDocument (the member's household's unit) + the member list; the restore's registry rebuild derives the per-genos cache exactly as before"),
            ],
            "P1d: a membership has no identity of its own, so it is a member entry inside its household's " +
            "document rather than a document per edge — its only key is the pair (household, genos) and every " +
            "fact about it is appended to the household-<networkId> stream. Residence is not stored anywhere: " +
            "it is Household.Unit and the member list, which RestoreHousingMarket's HousingRegistry.Rebuild " +
            "turns into the per-genos cache. A member whose genos has no document, and a snapshot membership " +
            "whose household has no document, both refuse by name."),

        new EntityLoadCoverage(
            "property",
            "PropertyDocument",
            "PersistedWorldState.Properties (written, NOT read since P1e)",
            [
                Document("NetworkId", "PropertyDocument (property_created)"),
                Document("Property", "PropertyDocument (property_created / property_updated / maintenance_paid / maintenance_skipped)"),
                Document("Property.Owner", "PropertyDocument.OwnerNetworkId (property_created) resolved against the companies and households"),
                Derived("Property.UnitCount", "the unit documents that name the property (HousingRegistry.Rebuild writes the same count)"),
                Derived("Property.IsShelter", "the creation fact's tier: every creation site sets the flag to exactly Tier == Shelter"),
            ],
            "P1e: every property component is produced by PropertyDocument and the facts its projection folds, " +
            "and the loader reads no property field from the world snapshot — the blob's properties collection is " +
            "still written (P2 removes it) but is no longer read at load. UnitCount is derived on purpose (it is " +
            "the membership function of the unit documents, and HousingRegistry.Rebuild overwrites it with " +
            "exactly that count), and IsShelter with it. The property's Condition is monthly " +
            "(maintenance_paid / maintenance_skipped carry the after-value) and never a checkpoint row."),

        new EntityLoadCoverage(
            "housing registry (derived index)",
            "(rebuilt)",
            "(not stored)",
            [
                Derived("HousingRegistry", "HousingRegistry.Rebuild, from the loaded properties, units and households — the same call the restore made before P1e"),
            ],
            "Not an entity and not a document: HousingRegistry is a derived O(1) index of housing relationships and " +
            "is rebuilt from the world after the load, which is what it already did (UnitsByProperty, " +
            "UnitByHousehold, HouseholdByGenos, MembersByHousehold, the vacant set). Its Market counters (rent " +
            "index, this month's rent and upkeep, evictions this year) are world-scoped state with no owning " +
            "entity and stay in the snapshot, exactly as UtilityNetwork does."),

        new EntityLoadCoverage(
            "housing unit",
            "HousingUnitDocument",
            "PersistedWorldState.HousingUnits (written, NOT read since P1e)",
            [
                Document("NetworkId", "HousingUnitDocument (housing_unit_built)"),
                Document("HousingUnit", "HousingUnitDocument (housing_unit_built / housing_unit_updated / unit_condition_assessed / unit_condemned / home_purchased / home_sold)"),
                Document("HousingUnit.Property", "HousingUnitDocument.PropertyNetworkId (housing_unit_built) resolved against PropertyDocument; a unit whose property document is missing refuses"),
                Document("HousingUnit.Owner", "HousingUnitDocument (home_purchased / home_sold) resolved against the companies and households"),
                Document("HeldForArrival", "HousingUnitDocument.IsHeldForArrival (units_held_for_arrival)"),
                Derived("HousingUnit.IsVacant", "the household documents: a unit no household's tenancy names is vacant (HousingRegistry.RefreshVacancy derives the same)"),
                Derived("HousingUnit.OccupantCount", "the occupying household document's member list (HousingRegistry.MoveIn derives the same)"),
            ],
            "P1e: every unit component is produced by HousingUnitDocument and the facts its projection folds, and " +
            "the loader reads no unit field from the world snapshot — the blob's housingUnits collection is still " +
            "written (P2 removes it) but is no longer read at load. IsVacant and OccupantCount are derived on " +
            "purpose: both are membership functions of the household facts and both are overwritten by " +
            "HousingRegistry.Rebuild on every restore, so a column would be a second answer to a question the " +
            "registry owns. The unit's Condition is monthly (unit_condition_assessed, maintenance_paid / " +
            "maintenance_skipped) and never a checkpoint row."),

        new EntityLoadCoverage(
            "household meter",
            "HouseholdMeterDocument (keyed by the household it is attached to)",
            "PersistedWorldState.HouseholdMeters (written, NOT read since P1e)",
            [
                Document("HouseholdNetworkId", "HouseholdMeterDocument.HouseholdNetworkId (the meter has no network id of its own; utility_meter_read)"),
                Document("HouseholdMeter", "HouseholdMeterDocument (utility_meter_read monthly / utility_bill_paid / utility_arrears_recorded / utility_service_cut_off)"),
            ],
            "P1e: one document per household, because HouseholdMeter is a component of the household entity — " +
            "RestoreConsumption adds it to the household, the snapshot keys it by household network id, and every " +
            "writer (UtilityConsumptionSystem, UtilityOutageSystem, RentSystem) reaches it through the household " +
            "it bills. A meter whose household has no HouseholdDocument refuses by name. A household with no " +
            "meter document does NOT refuse: a meter document is created by the household's first reading, so a " +
            "household formed after the last read has never had one and gets a fresh Full/Full meter, which is " +
            "what RestoreConsumption already gives it. The city's UtilityNetwork and BuildingServiceLink stay in " +
            "the snapshot: they are world- and building-scoped state with no owning household."),

        new EntityLoadCoverage(
            "relationship",
            "RelationshipDocument",
            "PersistedWorldState.Relationships (written, NOT read since P1f)",
            [
                Document("NetworkId", "RelationshipDocument.RelationshipNetworkId (relationship_formed)"),
                Document("Relationship", "RelationshipDocument (relationship_formed / relationship_ended; a null EndedTick is a live edge)"),
                Document("Relationship.From", "RelationshipDocument.FromGenosNetworkId (relationship_formed) resolved against GenosDocument; an edge naming a genos with no document refuses"),
                Document("Relationship.To", "RelationshipDocument.ToGenosNetworkId (relationship_formed) resolved against GenosDocument; an edge naming a genos with no document refuses"),
                Derived("RelationshipIndex", "RelationshipIndex.Rebuild, from the loaded Relationship components — the same call the restore made before P1f"),
            ],
            "P1f: every relationship component is produced by RelationshipDocument and the two facts its projection " +
            "folds, and the loader reads no relationship field from the world snapshot — the blob's relationships " +
            "collection is still written (P2 removes it) but is no longer read at load. Nothing new had to be " +
            "emitted for this family: relationship_formed covers creation and the Partner → ExPartner change, and " +
            "relationship_ended is emitted by every removal path (RemoveEdge, RemoveEdgesForGenos at a death, the " +
            "estate cleanup). Nothing had to be added to the document either: the ended tick looks ambiguous only in " +
            "the snapshot, where the capture gave a live ExPartner edge its since-tick, while the fold writes that " +
            "tick only in relationship_ended — so in the document it is null exactly when the edge is live. The " +
            "index is derived on purpose: it is rebuilt from the components on every restore and stores nothing of " +
            "its own."),

        new EntityLoadCoverage(
            "player social state",
            "PlayerDocument (social columns) + SocialRequestDocument + SocialRestrictionDocument",
            "PersistedWorldState.SocialEdges / SocialRequests / SocialSettings / SocialRestrictions (written, NOT read since P1f)",
            [
                Document("SocialEdge", "PlayerDocument.SocialEdges (social_edge_formed / social_edge_removed)"),
                Document("SocialPrivacy", "PlayerDocument.ShowDisplayName / AllowNearbyForNonFriends / FriendsOnlyMessages (social_settings_changed; SocialSettingsRecorded says a decision was made, so absent means the registry's own defaults)"),
                Document("SocialRequest", "SocialRequestDocument (social_request_created / social_request_answered) keyed by the request id; a request whose parties are not both known refuses"),
                Document("SocialRestriction", "SocialRestrictionDocument (social_restriction_applied / social_restriction_lifted) keyed by the moderation action id"),
                Derived("SocialRequest.Status (Expired)", "ExpiresTick <= tick, the same comparison SocialGraphService.ExpireRequestsLocked makes at read"),
                Derived("SocialRestriction (lapsed)", "UntilTick <= tick, the same comparison SocialGraphService.ActiveRestriction / AnyRestriction make at read"),
            ],
            "P1f: the social graph is PLAYER-keyed, not entity-keyed — it has no ECS component and no network id — so it " +
            "is loaded as the four collections the restore hands it. One document per player (the PlayerDocument whose " +
            "Id IS the player id) carries what a player owns and what has no identity of its own: the three privacy " +
            "settings and the player's outgoing edges. A request and a restriction get their own documents because " +
            "each carries an identity (a Guid) and a lifetime it is resolved by, the same shape RelationshipDocument " +
            "has. Their expiry is derived on purpose: it is a clock comparison against a deadline the document " +
            "carries, not a decision, and the same comparison runs at load. The attraction model version is not in " +
            "this family at all — it is settings, not entity state, and it stays a world-scoped snapshot field."),

        new EntityLoadCoverage(
            "office",
            "OfficeDocument",
            "PersistedWorldState.Offices (written, NOT read since P1g)",
            [
                Document("NetworkId", "OfficeDocument (office_created)"),
                Document("Office", "OfficeDocument (office_created / office_updated / office_closed)"),
                Document("Office.Company", "OfficeDocument.CompanyNetworkId (office_created) resolved against CompanyDocument; an office whose company document is missing refuses"),
                Derived("Office.SeatsUsed", "the loaded posting documents' open seats plus the loaded genos documents' employees, which is exactly OfficeSeatAccounting.UsedSeats / RefreshUsedSeats"),
            ],
            "P1g: every office component is produced by OfficeDocument and the three facts that already existed — " +
            "office_created, office_updated and office_closed — and the loader reads no office field from the world " +
            "snapshot; the blob's offices collection is still written (P2 removes it) but is no longer read at load. " +
            "What the facts were missing was emitters, not fields: the headquarters CompanyRepository.Add creates for " +
            "a generated company emitted nothing, and neither did the solvency path's closed office nor a " +
            "liquidation's. SeatsUsed is DERIVED on purpose: it is EmployeesInOffice + OpenSeatsForOffice, both " +
            "halves load from documents, and RefreshUsedSeats rewrites the cached field from exactly that sum on " +
            "every tick that moves a seat — so a column would be a second answer to a question the seat accounting " +
            "owns."),

        new EntityLoadCoverage(
            "job posting",
            "JobPostingDocument",
            "PersistedWorldState.Postings (written, NOT read since P1g)",
            [
                Document("NetworkId", "JobPostingDocument (job_posting_opened)"),
                Document("JobPosting", "JobPostingDocument (job_posting_opened / job_seat_reserved / job_seat_released / job_posting_salary_adjusted)"),
                Document("JobPosting.Company", "JobPostingDocument.CompanyNetworkId resolved against CompanyDocument"),
                Document("JobPosting.Office", "JobPostingDocument.OfficeNetworkId resolved against OfficeDocument; a posting whose office document is missing refuses"),
                Derived("JobPosting.IsClosed", "OpenSeats == 0, the test every use site makes and the condition every writer sets the flag in"),
                Derived("JobPosting.OpenSeats", "the fold of job_seat_reserved minus job_seat_released — every writer of the count states its movement"),
                Derived("OpenPosition", "one entity per open seat of the posting, which is what RestoreOrganisations already created from the count"),
            ],
            "P1g: every posting component is produced by JobPostingDocument and the posting's own facts. The open-seat " +
            "count is the interesting one: it is a maintained counter with six writers (opening, resizing, a hire " +
            "filling a seat, a resignation re-posting one, a player's reserved seat, the generator's pre-hire pass) and " +
            "no fact stated any of their movements, so a reloaded world's postings could not say how many seats they " +
            "had. They all emit job_seat_reserved / job_seat_released now, whose meaning is \"the open-seat count moved " +
            "by N\", and the seat entities stay derived from the count. JobPostingClosed gained Removed: the same fact " +
            "names two transitions — a posting that filled its last seat, and a posting that was destroyed — and only it " +
            "can tell them apart."),

        new EntityLoadCoverage(
            "job application",
            "JobApplicationDocument (keyed by the application's own Guid)",
            "PersistedWorldState.Applications (written, NOT read since P1g)",
            [
                Document("JobApplication.Id", "JobApplicationDocument.ApplicationId (job_application_submitted) — the application's own identity, minted at creation"),
                Document("JobApplication", "JobApplicationDocument (job_application_submitted / job_application_resolved / job_application_removed)"),
                Document("JobApplication.Applicant", "JobApplicationDocument.ApplicantNetworkId resolved against the loaded genoses; an application whose applicant is missing refuses"),
                Document("JobApplication.JobPosting", "JobApplicationDocument.PostingNetworkId resolved against JobPostingDocument; an application whose posting is missing refuses"),
            ],
            "P1g: an application had no fact at all. It is created by a tick-time hiring decision and destroyed by the " +
            "retention sweep, with nothing emitted for either, so a reloaded world lost every pending application and " +
            "nothing bounded the documents of the ones it swept. Three facts now state it: submitted, resolved and " +
            "removed. It gets its own document rather than riding on its posting's because it carries an identity (a " +
            "Guid) and moves independently of the posting — a filled posting rejects its remaining applications one by " +
            "one, and the sweep drops them oldest-first. Its identity is deliberately NOT the (applicant, posting) " +
            "pair: a rejected applicant may apply to the same posting again, so the world can hold two applications " +
            "for one pair."),

        new EntityLoadCoverage(
            "loan",
            "LoanDocument (keyed by LoanId)",
            "PersistedWorldState.Loans (written, NOT read since P1g)",
            [
                Document("Loan.LoanId", "LoanDocument.LoanId (loan_issued)"),
                Document("Loan", "LoanDocument (loan_issued / loan_payment_made / loan_payment_missed / loan_defaulted)"),
                Document("Loan.Company", "LoanDocument.CompanyNetworkId (loan_issued) resolved against CompanyDocument; a loan whose company document is missing refuses"),
            ],
            "P1g: every loan component is produced by LoanDocument and the four loan facts that already existed, with two " +
            "extensions — loan_issued now states the term and loan_payment_made the cycles remaining, neither of which " +
            "any fact carried, so a reloaded loan could not count its cycles down. Everything else was already exact: " +
            "the issue states the amount, rate and instalment, and the payment states the outstanding balance after it. " +
            "A loan has an identity worth a document of its own (LoanId, minted by LoanBook and carried by every loan " +
            "fact) rather than a list on the company's, and it outlives its borrower."),

        new EntityLoadCoverage(
            "pregnancy",
            "PregnancyDocument",
            "PersistedWorldState.Pregnancies (written, NOT read since P1n)",
            [
                Document("NetworkId", "PregnancyDocument.PregnancyNetworkId (pregnancy_started)"),
                Document("Pregnancy", "PregnancyDocument (pregnancy_started / pregnancy_progressed / pregnancy_lost / pregnancy_cancelled / birth_recorded)"),
                Document("Pregnancy.CarryingParent", "PregnancyDocument.CarryingParentNetworkId (pregnancy_started) resolved against GenosDocument; an unresolved pregnancy naming a genos with no document refuses"),
                Document("Pregnancy.OtherParent", "PregnancyDocument.OtherParentNetworkId (pregnancy_started) resolved against GenosDocument; an unresolved pregnancy naming a genos with no document refuses"),
                Document("Pregnancy.CarePaid / CareArrears / CareMonths / MissedCareMonths / Complications", "PregnancyDocument (pregnancy_progressed after-values — the month's care pass is their only writer)"),
                Derived("Pregnancy.Status (ReadyToBirth)", "Active && tick >= DueTick, the comparison PregnancySystem sets it with and BirthSystem births it on"),
                Derived("Pregnancy.ChildrenExpected", "one, which every creation site sets and nothing moves"),
            ],
            "P1n: every pregnancy component is produced by PregnancyDocument and the facts its projection folds, and the " +
            "loader reads no pregnancy field from the world snapshot — the blob's pregnancies collection is still " +
            "written (P2 removes it) but is no longer read at load. What the family was missing was not a document " +
            "(it existed) but facts: pregnancy_started carried no HealthAtConception and nothing stated the monthly " +
            "care at all, so five columns had no writer — pregnancy_started now states the health at conception, and " +
            "pregnancy_progressed carries the month's after-values (care paid and owed, months, missed months, " +
            "complications), emitted before the loss roll so a pregnancy's final month still records the care it was " +
            "given. ReadyToBirth is DERIVED on purpose rather than given a fact: the writer sets it on the one " +
            "comparison both readers make, so a fact would restate DueTick. A resolved pregnancy whose parent was " +
            "destroyed is history and is counted and dropped; an UNRESOLVED one naming a parent with no document " +
            "refuses by name, because a live pregnancy cannot outlive a parent."),

        new EntityLoadCoverage(
            "estate",
            "EstateDocument",
            "PersistedWorldState.EstateQueue (written, NOT read since P1n)",
            [
                Document("EstateRequest.Genos", "EstateDocument.DeceasedNetworkId (estate_settlement_requested) resolved against GenosDocument; an estate whose genos has no document refuses"),
                Document("EstateRequest", "EstateDocument (estate_settlement_requested states the whole request; estate_settled closes it)"),
                Document("EstateRequest.Household / Unit / OwnedUnit", "EstateDocument.HouseholdNetworkId / UnitNetworkId / OwnedUnitNetworkId (estate_settlement_requested)"),
                Document("EstateRequest.Heirs", "EstateDocument.HeirNetworkIds (estate_settlement_requested) — the death pass's decision, re-derived at settlement only when the index is available"),
                Document("estate settlement summary", "EstateDocument (estate_settled / inheritance_paid / escheat_recorded / trust_opened)"),
            ],
            "P1n: the estate queue is the one place in this family that is NOT a per-tick transient. DeathProcessingSystem " +
            "queues a request and EstateSettlementSystem settles it on a MONTHLY cadence, so a death's estate waits up to " +
            "a month and a save can catch it waiting — which is why the queue's content is stated rather than dropped. " +
            "estate_settlement_requested carried only the genos and the tick; it now carries the whole EstateRequest " +
            "(household, unit, owned unit, name, age, cause, both arrears in cents, and the heir list), because none of " +
            "it is derivable at load: the heirs are resolved after the partnerships have ended and the arrears are read " +
            "once, at the death, as the estate's debts. The summary columns the settlement writes are the settlement's " +
            "own facts. The blob's estateQueue collection is still written (P2 removes it) but is no longer read."),

        new EntityLoadCoverage(
            "trust",
            "TrustDocument",
            "PersistedWorldState.Trusts (written, NOT read since P1n)",
            [
                Document("NetworkId", "TrustDocument.TrustNetworkId (trust_opened)"),
                Document("TrustAccount", "TrustDocument (trust_opened / trust_guardian_reassigned)"),
                Document("TrustAccount.Beneficiary", "TrustDocument.BeneficiaryNetworkId (trust_opened) resolved against GenosDocument; a trust whose beneficiary has no document refuses"),
                Document("TrustAccount.Guardian", "TrustDocument.GuardianNetworkId (trust_opened / trust_guardian_reassigned) resolved against GenosDocument; a trust whose guardian has no document refuses — 0 is the stated no-guardian value"),
                Derived("TrustAccount.Balance", "the ledger fold: trust_opened states the opening balance the deposit leg funded (that leg is written before the trust exists), and each TrustRelease leg subtracts the money that left — TrustService is the single writer and writes a leg for every movement"),
            ],
            "P1n: every trust component is produced by TrustDocument and its facts, and the loader reads no trust field " +
            "from the world snapshot — the blob's trusts collection is still written (P2 removes it) but is no longer " +
            "read. THE BALANCE IS THE PHASE'S FINDING and it was already event-sourced: TrustService is the single writer " +
            "of TrustAccount.Balance and it records a ledger entry for every movement, so the trust's money is a fold of " +
            "the legs it is a party to, exactly as a company's cash is (P1g) — the old coverage note's claim that the " +
            "balance accrues per tick was wrong. What the facts were missing: trust_opened carried no ReleaseAgeTicks, " +
            "and the guardian pointer's replacement when a guardian dies emitted NOTHING (trust_guardian_reassigned is " +
            "new), so a reloaded trust pointed at a dead genos and the guard would have refused it by name. A released " +
            "trust has no document: trust_released deletes it, because the service destroys the entity."),

        new EntityLoadCoverage(
            "state care",
            "StateCareDocument (keyed by the child it belongs to)",
            "PersistedWorldState.StateCare (written, NOT read since P1n)",
            [
                Document("StateCare", "StateCareDocument (state_care_opened / state_care_closed)"),
                Document("StateCare.Child", "StateCareDocument.ChildNetworkId resolved against GenosDocument; a placement whose child has no document refuses"),
                Document("StateCare.SinceTick / MonthlyCostCents", "StateCareDocument (state_care_opened states both)"),
            ],
            "P1n: StateCare is a component OF THE CHILD — GuardianshipService adds it to the minor when nobody can take " +
            "them and removes it when someone does — so the child's network id is the document's identity and the " +
            "placement has no id of its own, exactly the shape HouseholdMeterDocument has on its household (P1e). TWO " +
            "existing facts state the whole placement and neither needed extending: state_care_opened carries the since " +
            "tick and the monthly cost, state_care_closed ends it and the document goes with the component. " +
            "MonthlyCostCents is stated, NOT a policy read: it is GuardianshipOptions.StateCareMonthlyCost at the " +
            "moment of the placement, and reading the option at load would silently reprice every existing placement " +
            "whenever the setting changed. GuardianshipOptions and InheritanceOptions are SETTINGS, not entity state, " +
            "and stay world-scoped snapshot fields. The guardian edge a placement closes into is a Relationship (P1f's " +
            "document), not a second state-care fact: guardianship_assigned names the guardian, and the edge it creates " +
            "is what the RelationshipIndex is rebuilt from."),

        new EntityLoadCoverage(
            "family invitation",
            "FamilyInvitationDocument (keyed by the invitation's Guid)",
            "PersistedWorldState.FamilyInvitations (written, NOT read since P1n)",
            [
                Document("FamilyInvitation.Id", "FamilyInvitationDocument.Id (player_invited) — the Guid the world mints and the client answers with"),
                Document("FamilyInvitation", "FamilyInvitationDocument (player_invited / player_invitation_responded)"),
                Document("FamilyInvitation.From / To", "FamilyInvitationDocument.FromGenosNetworkId / ToGenosNetworkId (player_invited) resolved against GenosDocument; an invitation whose party is gone is counted and dropped, not refused"),
                Derived("FamilyInvitation.Status (Expired)", "tick > ExpiresTick — the comparison every reader makes; nothing writes Expired, so the document carries the deadline and the load restores the status a fact stated"),
            ],
            "P1n: an invitation carries an identity (a Guid) and a lifetime it is resolved by, so it gets its own document " +
            "rather than a list on either genos's — the same decision SocialRequestDocument made (P1f). The facts already " +
            "existed (player_invited / player_invitation_responded) but ONE OF THEM WAS AMBIGUOUS: player_invited is " +
            "emitted both for this entity and for the player-keyed PlayerRelationshipInvitation, which has no entity at " +
            "all, so the fact now carries the entity's network id and the fold writes a document only for the non-zero " +
            "one — otherwise a player-keyed invitation would have been rebuilt as an entity the world never had. " +
            "player_invitation_responded applies only to a document that exists, the same split by another route. " +
            "Expiry is derived at read and deliberately not written into the component at load: one of the two " +
            "lookups tests the status alone, so materialising Expired would change behaviour across a restart. An " +
            "invitation whose party was destroyed is counted and dropped — invitations are never destroyed either, and " +
            "the family reads them by the entity they target."),

        new EntityLoadCoverage(
            "player profile",
            "PlayerDocument (the profile columns) — no second player document",
            "PersistedWorldState.PlayerProfiles (written, NOT read since P1n)",
            [
                Document("PlayerProfile", "PlayerDocument (player_profile_created / player_command_applied / genos_died / player_awaiting_continuation / player_continuation_applied / player_respawn_child_created)"),
                Document("PlayerProfile.PlayerId", "PlayerDocument.Id — the document's identity IS the player id, which is why the profile folds here"),
                Derived("PlayerProfile.LastGenosTraits", "the last life's own GenosDocument trait payload (the same values, not a second copy)"),
            ],
            "P1n: PersistedPlayerProfile was a second row per player keyed by the player id, which is exactly the identity " +
            "PlayerDocument already has, so it folds into that document rather than a new one — the argument P1f made " +
            "for the social settings and the edges. Four facts state its columns: player_profile_created the creation " +
            "tick, player_command_applied the last action tick, genos_died the previous life's name, age, household and " +
            "death tick, player_continuation_applied the clear after a continuation attaches the new life. Two things " +
            "had no fact at all: the pending respawn child (player_respawn_child_created is new — child_born and " +
            "birth_recorded describe the child's parents, not the player's pointer at it) and LastGenosTraits, which is " +
            "DERIVED from the dead genos's own document instead of being stored twice. LastSequence is carried and " +
            "folded from nothing because NOTHING WRITES IT — no code assigns it, so it is always 0; the finding is " +
            "stated rather than fixed. PlayerLives and PlayerRelationshipInvitations are not this entry and are still " +
            "read from the snapshot."),
    ];

    /// <summary>
    /// The enumeration is exhaustive <b>by construction</b>: this throws when an entity type declares no
    /// component, or a component names no carrier. It is called by every load, so a table edited into an
    /// incoherent state refuses the load instead of quietly guarding nothing.
    /// </summary>
    public static void Validate()
    {
        if (Entities.Count == 0)
            throw new WorldLoadCoverageException("world", "(the coverage enumeration)", "every entity type",
                "the loader's coverage table is empty, so nothing is guarded");

        foreach (var entity in Entities)
        {
            if (entity.Components.Count == 0)
                throw new WorldLoadCoverageException(entity.Entity, "(every instance)", "every component",
                    "the entity type declares no required component, so a missing one could never be noticed");

            foreach (var component in entity.Components)
            {
                if (string.IsNullOrWhiteSpace(component.Component))
                    throw new WorldLoadCoverageException(entity.Entity, "(every instance)", "(unnamed)",
                        "a declared component has no name");

                if (string.IsNullOrWhiteSpace(component.CarrierName))
                    throw new WorldLoadCoverageException(entity.Entity, "(every instance)", component.Component,
                        "no carrier is declared for it, so the load cannot say what produces it");
            }
        }
    }

    /// <summary>
    /// One line per entity type: what it is loaded from and how many components each carrier owes. Logged
    /// at boot so the table in the PR is also in the server log.
    /// </summary>
    public static IEnumerable<string> Describe()
    {
        foreach (var entity in Entities)
        {
            var fromDocuments = entity.Components.Count(c => c.Carrier == LoadCarrier.Document);
            var derived = entity.Components.Count(c => c.Carrier == LoadCarrier.Derived);
            var fromSnapshot = entity.Components.Count - fromDocuments - derived;
            yield return $"{entity.Entity}: document={entity.Document ?? "(none)"}, " +
                         $"snapshot={entity.SnapshotCollection ?? "(none)"}, " +
                         $"{fromDocuments} component(s) from documents, {derived} derived at load, " +
                         $"{fromSnapshot} from the snapshot";
        }
    }
}
