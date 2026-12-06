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
            "PersistedWorldState.Companies",
            [
                Document("NetworkId", "CompanyDocument"),
                Document("CompanyName", "CompanyDocument"),
                Document("CompanyAccount", "CompanyDocument"),
                Snapshot("Office", "PersistedWorldState.Offices"),
                Snapshot("Employee", "PersistedWorldState.Genoses"),
                Snapshot("Loan", "PersistedWorldState.Loans"),
                Snapshot("PendingRevenue", "PersistedWorldState.PendingRevenue"),
            ],
            "The document carries identity, name, balance, reserved, arrears, revenue/wages last cycle " +
            "and solvency; the cycle counters, loss carry-forward and arrears-cycle history do not exist " +
            "in any fact, so they come from the snapshot. Offices, loans and pending revenue have no " +
            "document yet."),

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
            "The unit's rent tier and HouseholdMeter are the housing-unit family's (P1e): the household's " +
            "UtilityArrears and NoUtilities are folded from the utility facts and re-synced from the meter " +
            "there, so the 'household meter' entry below still refuses until P1e lands."),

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
            "housing unit",
            null,
            "PersistedWorldState.HousingUnits",
            [
                Snapshot("NetworkId", "PersistedHousingUnit"),
                Snapshot("HousingUnit", "PersistedHousingUnit"),
            ],
            "No document. Occupant count, purchase price, condemnation and condition are rewritten every " +
            "tick by the housing systems and no fact states them; the unit's own document would need a " +
            "checkpoint. Snapshot-sourced until then."),

        new EntityLoadCoverage(
            "household membership",
            null,
            "PersistedWorldState.HouseholdMembers",
            [
                Snapshot("NetworkId", "PersistedHouseholdMember"),
                Snapshot("HouseholdMember", "PersistedHouseholdMember"),
            ],
            "No document, although HouseholdMemberJoined/Left are facts: the member entity's role and " +
            "the household head are also rewritten by family systems, so a document alone would not be " +
            "exact. Snapshot-sourced until then."),

        new EntityLoadCoverage(
            "household meter",
            null,
            "PersistedWorldState.HouseholdMeters",
            [
                Snapshot("NetworkId", "PersistedHouseholdMeter"),
                Snapshot("HouseholdMeter", "PersistedHouseholdMeter"),
            ],
            "No document (P1e owns the meter): consumption and arrears counters are tick-recomputed, and the " +
            "monthly read writes them. Snapshot-sourced and refusing until P1e — the household's own " +
            "UtilityArrears/NoUtilities are document-carried from the utility facts (P1d) and re-synced from " +
            "this meter every month."),

        new EntityLoadCoverage(
            "relationship",
            "RelationshipDocument",
            "PersistedWorldState.Relationships",
            [
                Snapshot("NetworkId", "PersistedRelationship"),
                Snapshot("Relationship", "PersistedRelationship"),
            ],
            "The document holds the formed/ended edge exactly (it is folded from RelationshipFormed/" +
            "Ended), but the ECS relationship lives in the relationship index the restore rebuilds from " +
            "the snapshot's edge list, and the index also carries scores and decay state no document " +
            "has. Snapshot-sourced until the index is document-fed."),

        new EntityLoadCoverage(
            "property",
            null,
            "PersistedWorldState.Properties",
            [
                Snapshot("NetworkId", "PersistedProperty"),
                Snapshot("Property", "PersistedProperty"),
            ],
            "No document. PropertyCreated/PropertyUpdated facts exist but condition, neighbourhood and " +
            "upkeep are rewritten every maintenance cycle. Snapshot-sourced."),

        new EntityLoadCoverage(
            "office",
            null,
            "PersistedWorldState.Offices",
            [
                Snapshot("NetworkId", "PersistedOffice"),
                Snapshot("Office", "PersistedOffice"),
            ],
            "No document. OfficeCreated/OfficeUpdated/OfficeClosed facts exist and a document could be " +
            "folded from them; the seat counts are tick-recomputed, so it would need a checkpoint too. " +
            "Snapshot-sourced."),

        new EntityLoadCoverage(
            "job posting",
            null,
            "PersistedWorldState.Postings",
            [
                Snapshot("NetworkId", "PersistedPosting"),
                Snapshot("JobPosting", "PersistedPosting"),
            ],
            "No document. JobPostingOpened/Closed carry the posting but not the live open-seat count. " +
            "Snapshot-sourced."),

        new EntityLoadCoverage(
            "job application",
            null,
            "PersistedWorldState.Applications",
            [
                Snapshot("NetworkId", "PersistedApplication"),
                Snapshot("JobApplication", "PersistedApplication"),
            ],
            "No document, and no fact: an application is created by a tick-time decision and only its " +
            "outcome is ever emitted. Snapshot-sourced until applications are event-sourced."),

        new EntityLoadCoverage(
            "loan",
            null,
            "PersistedWorldState.Loans",
            [
                Snapshot("NetworkId", "PersistedLoan"),
                Snapshot("Loan", "PersistedLoan"),
            ],
            "No document. LoanIssued/PaymentMade/Missed/Defaulted facts exist and a document could be " +
            "folded from them, but outstanding/cycles-remaining are recomputed per cycle. " +
            "Snapshot-sourced."),

        new EntityLoadCoverage(
            "pregnancy",
            "PregnancyDocument",
            "PersistedWorldState.Pregnancies",
            [
                Snapshot("NetworkId", "PersistedPregnancy"),
                Snapshot("Pregnancy", "PersistedPregnancy"),
            ],
            "The document holds identity, parents, dates, risk, status and money, but not " +
            "HealthAtConception, Complications, LastProgressTick, CareMonths or MissedCareMonths — all " +
            "rewritten by the pregnancy system and stated by no fact. Snapshot-sourced until the " +
            "document carries them."),

        new EntityLoadCoverage(
            "estate",
            "EstateDocument",
            "PersistedWorldState.EstateQueue",
            [
                Snapshot("NetworkId", "PersistedEstateRequest"),
                Snapshot("EstateRequest", "PersistedEstateRequest"),
            ],
            "EstateDocument is a settlement summary (assets, debts, distributed, escheat); the queue the " +
            "restore replays also carries the heir list and the pending-settlement state. " +
            "Snapshot-sourced until the document carries the queue."),

        new EntityLoadCoverage(
            "trust",
            null,
            "PersistedWorldState.Trusts",
            [
                Snapshot("NetworkId", "PersistedTrust"),
                Snapshot("TrustAccount", "PersistedTrust"),
            ],
            "No document, although TrustOpened/TrustReleased are facts: the release age and the balance " +
            "accrue per tick. Snapshot-sourced."),

        new EntityLoadCoverage(
            "social edge",
            null,
            "PersistedWorldState.SocialEdges",
            [
                Snapshot("NetworkId", "PersistedSocialEdge"),
                Snapshot("SocialEdge", "PersistedSocialEdge"),
            ],
            "No document. Player social edges are player-scoped, not genos-scoped, and the audit " +
            "documents carry moderation rather than the graph. Snapshot-sourced."),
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
            var fromSnapshot = entity.Components.Count - fromDocuments;
            yield return $"{entity.Entity}: document={entity.Document ?? "(none)"}, " +
                         $"snapshot={entity.SnapshotCollection ?? "(none)"}, " +
                         $"{fromDocuments} component(s) from documents, {fromSnapshot} from the snapshot";
        }
    }
}
