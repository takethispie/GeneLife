using Genelife.Api.Models;
using Genelife.Api.Persistence;
using Marten;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Services;

/// <summary>
/// <b>The load path</b> (P1b/P1c, <c>docs/plans/event-sourced-world-state.md</c> §3.2, §3.4 and §5): turns the
/// projection's documents plus the snapshot's non-entity state into the state the engine builds the ECS world
/// from, and enforces the coverage contract on the way.
///
/// <para>
/// <b>P1c: a genos loads from its document and the checkpoint alone.</b> The world snapshot's
/// <c>Genoses</c> collection is still <b>written</b> (P2 removes it from the save schema), but this load
/// <b>does not read it</b> for genos state: no field of a loaded genos comes from the blob. The genoses the
/// engine restores are built here, from <see cref="GenosDocument"/> — identity and age from
/// <c>genos_created</c>, needs/action/position/move state from the 600-tick checkpoint folded by
/// <see cref="Projections.GenosProjection"/>, and traits, appearance, birth linkage, lifecycle, health,
/// schooling, wallet and savings, consumption, pension, employment, claims, retirement, unemployment and job
/// search from the facts P1c folds (<c>Genelife.Infrastructure/Projections/GenosProjection.Residuals.cs</c>).
/// </para>
///
/// <para>
/// <b>What the load does, in order</b> (§3.2's boot order, minus the plane, which
/// <c>SimulationManager</c> decodes before this runs):
/// </para>
/// <list type="number">
/// <item>read the entity documents the inline projections maintain;</item>
/// <item>verify the coverage enumeration is coherent (<see cref="WorldLoadCoverage.Validate"/>);</item>
/// <item>build every genos from its document, refusing — naming the component and the entity — when the
/// document cannot produce one (no document, no name, no folded checkpoint);</item>
/// <item>build every household and membership from its document the same way (P1d);</item>
/// <item>build every property, unit and household meter from its document the same way (P1e);</item>
/// <item>build every relationship edge and the player-keyed social state from their documents (P1f);</item>
/// <item>build every company, office, posting, application and loan from its document the same way (P1g);</item>
/// <item>build every pregnancy, trust, state-care placement, family invitation, queued estate and player profile from
/// its document the same way (P1n, see <c>WorldRestoreService.Family.cs</c>);</item>
/// <item>hand the state to the engine, which builds the world and rebuilds the derived indices.</item>
/// </list>
///
/// <para>
/// <b>One stated non-refusal.</b> A document whose <c>TraitsMigrated</c> is false comes from a creation fact
/// written before P1c, which states no traits. That is not a gap hidden behind a default: the restore's
/// existing migration path derives the trait set deterministically from the world seed and the network id
/// (<c>TraitsGenerator.Create(seed, networkId, TraitSource.Migration)</c>), so the same world always yields
/// the same traits. Every such document is counted in the load's notes.
/// </para>
///
/// <para>
/// <b>P1d: a household loads from its document alone.</b> <c>Household</c>, <c>HouseholdMember</c> and
/// <c>Residence</c> are built here from <see cref="HouseholdDocument"/> — identity and head from
/// <c>household_formed</c> / <c>household_head_changed</c> / the member list, the tenancy from
/// <c>tenancy_started</c> / <c>household_relocated</c> / <c>household_moved</c> / <c>tenant_evicted</c> /
/// <c>household_homeless</c>, the rent from <c>tenancy_started</c> / <c>household_rent_adjusted</c>, the arrears
/// and the notice ladder from the rent and utility facts, the debt from <c>tenant_evicted</c>, and the
/// membership edges from <c>household_member_joined</c> / <c>household_member_left</c> / <c>child_born</c>
/// (<c>Genelife.Infrastructure/Projections/HouseholdProjection.cs</c>). The blob's <c>Households</c> and
/// <c>HouseholdMembers</c> collections are still <b>written</b> (P2 removes them from the save schema) and are
/// <b>no longer read</b> at load: the only thing this load takes from them is the set of ids they think
/// exist, and a household or membership the blob lists without a document is a refusal, not a silent drop.
/// </para>
///
/// <para>
/// <b>P1e: a housing unit, a property and a household meter each load from their document alone.</b>
/// <c>HousingUnit</c>, <c>Property</c>, <c>HouseholdMeter</c> and the <c>HeldForArrival</c> marker are built
/// here from <see cref="HousingUnitDocument"/>, <see cref="PropertyDocument"/> and
/// <see cref="HouseholdMeterDocument"/> — the unit's identity, siting, tier, capacity, rent, condition, price,
/// owner and condemnation from <c>housing_unit_built</c> / <c>housing_unit_updated</c> /
/// <c>unit_condition_assessed</c> / <c>unit_condemned</c> / <c>home_purchased</c> / <c>home_sold</c> /
/// <c>units_held_for_arrival</c>, the property's from <c>property_created</c> / <c>property_updated</c> /
/// <c>maintenance_paid</c> / <c>maintenance_skipped</c>, and the meter's from <c>utility_meter_read</c> and the
/// utility facts that move its money. <c>IsVacant</c>, <c>OccupantCount</c> and <c>Property.UnitCount</c> are
/// derived from the household and unit documents rather than carried (see <c>BuildHousing</c>). The blob's
/// <c>Properties</c>, <c>HousingUnits</c> and <c>HouseholdMeters</c> collections are still <b>written</b> (P2
/// removes them from the save schema) and are <b>no longer read</b> at load: the only thing this load takes
/// from them is the set of ids they think exist, and a property or unit the blob lists without a document is a
/// refusal, not a silent drop.
/// </para>
///
/// <para>
/// <b>P1f: a relationship loads from its document, and so does the social graph.</b> Every live
/// <c>Relationship</c> edge is built here from <see cref="RelationshipDocument"/> — identity, both endpoints,
/// kind, source and since-tick — and the <c>RelationshipIndex</c> is rebuilt from those components as it always
/// was. Two facts already stated the whole component (<c>relationship_formed</c>, which the engine also emits for
/// a change, and <c>relationship_ended</c>), so this family needed no new fact; what it needed was the
/// document, which needed nothing added: <see cref="RelationshipDocument.EndedTick"/> is written only by
/// <c>relationship_ended</c>, so it is null exactly when the edge is live. The player-keyed social state —
/// edges, privacy settings, friend requests and moderation restrictions — is built from the players'
/// <see cref="PlayerDocument"/>s, <see cref="SocialRequestDocument"/> and <see cref="SocialRestrictionDocument"/>;
/// the blob's <c>Relationships</c>, <c>SocialEdges</c>, <c>SocialRequests</c>, <c>SocialSettings</c> and
/// <c>SocialRestrictions</c> collections are still <b>written</b> and are <b>no longer read</b> at load.
/// </para>
///
/// <para>
/// <b>P1g: a company loads from its document, and so do its offices, postings, applications and loans.</b> The company
/// family is built here from <see cref="CompanyDocument"/>, <see cref="OfficeDocument"/>, <see cref="JobPostingDocument"/>,
/// <see cref="JobApplicationDocument"/> and <see cref="LoanDocument"/> — see
/// <c>WorldRestoreService.Companies.cs</c> for the per-field account, the derived values and every refusal — and the
/// blob's <c>Companies</c>, <c>Offices</c>, <c>Postings</c>, <c>Applications</c> and <c>Loans</c> collections are still
/// <b>written</b> and are <b>no longer read</b> at load. One collection of the family does stay in the snapshot, and it
/// says why there: <c>PendingRevenue</c> is a per-company buffer of consumer demand that the revenue pass empties
/// every pay cycle, so a fact per purchase would state something the next cycle deletes.
/// </para>
///
/// <para>
/// <b>P1n: the estate and family family loads from documents too.</b> <c>Pregnancy</c>, <c>TrustAccount</c>,
/// <c>StateCare</c>, <c>FamilyInvitation</c>, the estate queue's <c>EstateRequest</c> rows and the player profiles are
/// built here from <see cref="PregnancyDocument"/>, <see cref="TrustDocument"/>, <see cref="StateCareDocument"/>,
/// <see cref="FamilyInvitationDocument"/>, <see cref="EstateDocument"/> and the players' own
/// <see cref="PlayerDocument"/>s — see <c>WorldRestoreService.Family.cs</c> for the per-component account, the two
/// derived values and every refusal — and the blob's <c>Pregnancies</c>, <c>Trusts</c>, <c>StateCare</c>,
/// <c>FamilyInvitations</c>, <c>EstateQueue</c> and <c>PlayerProfiles</c> collections are still <b>written</b> and are
/// <b>no longer read</b> at load. Two collections of the family's neighbourhood do <b>not</b> move, and each says why:
/// <c>MortalityLog</c> is world-scoped history that the population metrics read at load (and that every
/// <c>genos_died</c> restates, so it is a stated P2 debt rather than this phase's), and <c>PlayerLives</c> /
/// <c>PlayerRelationshipInvitations</c> are the player-keyed life and invitation state that is still read from the
/// snapshot.
/// </para>
///
/// <para>
/// <b>One stated non-refusal on the meter.</b> A meter document is created by the household's first reading
/// (the generator emits one) and deleted when the household dissolves, so a meter with no household is a
/// refusal — but a <i>household</i> with no meter document is not. A household formed after the last reading
/// has never had one, and its meter is a fresh <c>Full/Full</c> one, which is what the restore already gives
/// it (<c>RestoreConsumption</c>'s bootstrap).
/// </para>
/// </summary>
public sealed partial class WorldRestoreService : IWorldLoader
{
    private readonly IDocumentStore? documentStore;
    private readonly ILogger<WorldRestoreService>? logger;

    public WorldRestoreService(IDocumentStore? documentStore = null, ILogger<WorldRestoreService>? logger = null)
    {
        this.documentStore = documentStore;
        this.logger = logger;
    }

    /// <inheritdoc />
    public async Task<WorldLoadResult> LoadAsync(
        PersistedWorldState snapshot,
        CancellationToken cancellationToken = default)
    {
        // Exhaustive by construction: a table edited into an incoherent state refuses the load here
        // rather than guarding nothing.
        WorldLoadCoverage.Validate();

        var notes = new List<string>();

        if (documentStore is null)
        {
            notes.Add("no document store: the world loaded from the snapshot alone; no entity document was read");
            logger?.LogWarning(
                "World load: no document store, so the entity documents were not read and the coverage " +
                "guard could only check its enumeration. The world loads from the snapshot's entity " +
                "collections.");
            return WorldLoadResult.Unchanged(snapshot, notes.ToArray());
        }

        await using var session = documentStore.LightweightSession();

        var genosDocuments = await session.Query<GenosDocument>().ToListAsync();
        var companyDocuments = await session.Query<CompanyDocument>().ToListAsync();
        var householdDocuments = await session.Query<HouseholdDocument>().ToListAsync();
        var propertyDocuments = await session.Query<PropertyDocument>().ToListAsync();
        var unitDocuments = await session.Query<HousingUnitDocument>().ToListAsync();
        var meterDocuments = await session.Query<HouseholdMeterDocument>().ToListAsync();
        var relationshipDocuments = await session.Query<RelationshipDocument>().ToListAsync();
        var playerDocuments = await session.Query<PlayerDocument>().ToListAsync();
        var socialRequestDocuments = await session.Query<SocialRequestDocument>().ToListAsync();
        var socialRestrictionDocuments = await session.Query<SocialRestrictionDocument>().ToListAsync();
        var officeDocuments = await session.Query<OfficeDocument>().ToListAsync();
        var postingDocuments = await session.Query<JobPostingDocument>().ToListAsync();
        var applicationDocuments = await session.Query<JobApplicationDocument>().ToListAsync();
        var loanDocuments = await session.Query<LoanDocument>().ToListAsync();
        // P1n: the estate and family family's documents.
        var pregnancyDocuments = await session.Query<PregnancyDocument>().ToListAsync();
        var trustDocuments = await session.Query<TrustDocument>().ToListAsync();
        var stateCareDocuments = await session.Query<StateCareDocument>().ToListAsync();
        var invitationDocuments = await session.Query<FamilyInvitationDocument>().ToListAsync();
        var estateDocuments = await session.Query<EstateDocument>().ToListAsync();

        var genosById = IndexByNetworkId(genosDocuments, document => document.NetworkId, notes, "GenosDocument");
        var companiesById = IndexByNetworkId(companyDocuments, document => document.NetworkId, notes, "CompanyDocument");

        var genoses = BuildGenoses(snapshot, genosById, notes, out var derivedTraits, out var uncheckpointed);

        var (households, householdMembers, householdsNotRestored) =
            BuildHouseholds(snapshot, householdDocuments, genosById, notes);
        var snapshotHouseholds = snapshot.Households.Count;
        var snapshotHouseholdMembers = snapshot.HouseholdMembers.Count;
        // The household half of the state is replaced, not merged: the document is the carrier (P1d).
        snapshot.Households = households;
        snapshot.HouseholdMembers = householdMembers;

        var (properties, units, meters, unitsHeld) =
            BuildHousing(snapshot, propertyDocuments, unitDocuments, meterDocuments, householdDocuments, notes);
        var snapshotProperties = snapshot.Properties.Count;
        var snapshotUnits = snapshot.HousingUnits.Count;
        var snapshotMeters = snapshot.HouseholdMeters.Count;
        // The housing half of the state is replaced, not merged: the documents are the carriers (P1e).
        snapshot.Properties = properties;
        snapshot.HousingUnits = units;
        snapshot.HouseholdMeters = meters;

        // P1f: the relationship family and the player-keyed social state, both from their documents alone.
        var snapshotRelationships = snapshot.Relationships.Count;
        var (relationships, endedRelationships) =
            BuildRelationships(snapshot, relationshipDocuments, genosById, notes);
        snapshot.Relationships = relationships;

        var snapshotSocialEdges = snapshot.SocialEdges.Count;
        var snapshotSocialRequests = snapshot.SocialRequests.Count;
        var snapshotSocialRestrictions = snapshot.SocialRestrictions.Count;
        var snapshotSocialSettings = snapshot.SocialSettings.Count;
        var social = BuildSocial(snapshot, playerDocuments, socialRequestDocuments, socialRestrictionDocuments, notes);
        snapshot.SocialEdges = social.Edges;
        snapshot.SocialRequests = social.Requests;
        snapshot.SocialSettings = social.Settings;
        snapshot.SocialRestrictions = social.Restrictions;

        if (householdDocuments.Count == 0 && snapshotHouseholds > 0)
        {
            logger?.LogCritical(
                "World load: the world snapshot carries {HouseholdCount} households and there is not one " +
                "HouseholdDocument. Since P1d a household loads from its document alone, so this load " +
                "refuses: the inline projections have not run over this store.",
                snapshotHouseholds);
        }

        // ---- P1g: the company family, from its documents alone -------------------------------------------
        var snapshotCompanies = snapshot.Companies.Count;
        var snapshotOffices = snapshot.Offices.Count;
        var snapshotPostings = snapshot.Postings.Count;
        var snapshotApplications = snapshot.Applications.Count;
        var snapshotLoans = snapshot.Loans.Count;

        var companies = BuildCompanies(snapshot, companiesById);
        snapshot.Companies = companies;

        var (offices, postings, applications, derivedSeats) = BuildOrganisations(
            snapshot, officeDocuments, postingDocuments, applicationDocuments, genoses, companiesById, notes);
        snapshot.Offices = offices;
        snapshot.Postings = postings;
        snapshot.Applications = applications;

        var loans = BuildLoans(snapshot, loanDocuments, companiesById, notes);
        snapshot.Loans = loans;

        // ---- P1n: the estate and family family, from its documents alone ---------------------------------
        var snapshotPregnancies = snapshot.Pregnancies.Count;
        var snapshotTrusts = snapshot.Trusts.Count;
        var snapshotStateCare = snapshot.StateCare.Count;
        var snapshotInvitations = snapshot.FamilyInvitations.Count;
        var snapshotEstateQueue = snapshot.EstateQueue.Count;
        var snapshotPlayerProfiles = snapshot.PlayerProfiles.Count;

        var (pregnancies, droppedPregnancies) =
            BuildPregnancies(snapshot, pregnancyDocuments, genosById, notes);
        snapshot.Pregnancies = pregnancies;

        var trusts = BuildTrusts(snapshot, trustDocuments, genosById, notes);
        snapshot.Trusts = trusts;

        var stateCare = BuildStateCare(snapshot, stateCareDocuments, genosById, notes);
        snapshot.StateCare = stateCare;

        var (invitations, droppedInvitations) =
            BuildFamilyInvitations(snapshot, invitationDocuments, genosById, notes);
        snapshot.FamilyInvitations = invitations;

        var estateQueue = BuildEstateQueue(snapshot, estateDocuments, genosById, notes);
        snapshot.EstateQueue = estateQueue;

        var playerProfiles =
            BuildPlayerProfiles(snapshot, playerDocuments, genosById, notes, out var derivedProfileTraits);
        snapshot.PlayerProfiles = playerProfiles;

        // The genos half of the state is replaced, not merged: the document is the carrier. The snapshot's
        // Genoses collection is deliberately not consulted (P1c) and is not handed to the engine.
        var snapshotGenoses = snapshot.Genoses.Count;
        snapshot.Genoses = genoses;

        if (genosDocuments.Count == 0 && snapshotGenoses > 0)
        {
            logger?.LogCritical(
                "World load: the world snapshot carries {GenosCount} genoses and there is not one " +
                "GenosDocument. P1c loads genoses from their documents only, so this load refuses: the " +
                "inline projections have not run over this store.",
                snapshotGenoses);
        }

        notes.Add($"genoses: {genoses.Count} built from GenosDocument and the checkpoint, " +
                  $"{snapshotGenoses} snapshot record(s) not read, {derivedTraits} with deterministically " +
                  $"derived traits (creation fact before P1c), {uncheckpointed} without a folded checkpoint");
        notes.Add($"households: {households.Count} built from HouseholdDocument, {snapshotHouseholds} " +
                  $"snapshot record(s) not read, {householdMembers.Count} membership(s) folded from the " +
                  $"documents' member lists, {snapshotHouseholdMembers} snapshot membership record(s) not " +
                  $"read, {householdsNotRestored} household(s) not restored (every member left: no head and " +
                  $"no unit to rebuild)");
        notes.Add("households: the blob's households and householdMembers collections are still written and " +
                  "are no longer read at load (P1d; P2 removes them from the save schema)");
        notes.Add($"housing: {properties.Count} property/ies and {units.Count} unit(s) built from their " +
                  $"documents, {snapshotProperties} property and {snapshotUnits} unit snapshot record(s) not " +
                  $"read, {unitsHeld} unit(s) restored as held for arrival; {meters.Count} meter(s) built from " +
                  $"their documents, {snapshotMeters} snapshot meter record(s) not read");
        notes.Add("housing: the blob's properties, housingUnits and householdMeters collections are still " +
                  "written and are no longer read at load (P1e; P2 removes them from the save schema). The " +
                  "unit's IsVacant and OccupantCount and the property's UnitCount are derived at load from the " +
                  "household and unit documents, exactly as HousingRegistry.Rebuild derives them. The rest of " +
                  "this family's keys stay in the blob and are still read, each because it is not this " +
                  "family's: HousingMarket and HousingMetricHistory are world-scoped counters and history with " +
                  "no owning entity; UtilityNetworks and ServiceLinks are the city's and its buildings' utility " +
                  "state, which P1e explicitly leaves alone; ConstructionProjects are projects, not units; " +
                  "HousingMigrated is a schema flag.");
        logger?.LogInformation(
            "World load: {PropertyCount} properties, {UnitCount} units ({UnitsHeld} held for arrival) and " +
            "{MeterCount} household meters built from their documents (the snapshot's " +
            "{SnapshotProperties}/{SnapshotUnits}/{SnapshotMeters} record(s) were not read)",
            properties.Count,
            units.Count,
            unitsHeld,
            meters.Count,
            snapshotProperties,
            snapshotUnits,
            snapshotMeters);

        notes.Add($"relationships: {relationships.Count} edge(s) built from RelationshipDocument, " +
                  $"{endedRelationships} ended edge(s) folded but not restored (the graph destroyed them when " +
                  $"they ended), {snapshotRelationships} snapshot record(s) not read");
        notes.Add("relationships: the blob's relationships collection is still written and is no longer read at " +
                  "load (P1f; P2 removes it from the save schema). A live edge is a document whose ended tick " +
                  "is null, and the RelationshipIndex is not a document: it is rebuilt from the loaded " +
                  "components, exactly as it always was.");
        notes.Add($"social: {social.Edges.Count} edge(s), {social.Requests.Count} request(s), " +
                  $"{social.Restrictions.Count} restriction(s) and {social.Settings.Count} settings row(s) built " +
                  "from the player, request and restriction documents; the snapshot's " +
                  $"{snapshotSocialEdges}/{snapshotSocialRequests}/{snapshotSocialRestrictions}/" +
                  $"{snapshotSocialSettings} record(s) were not read");
        notes.Add("social: the blob's socialEdges, socialRequests, socialSettings and socialRestrictions " +
                  "collections are still written and are no longer read at load (P1f; P2 removes them from the " +
                  "save schema). A request's expiry and a restriction's lapse are DERIVED from the deadline the " +
                  "document carries — the same tick comparison the graph makes at read — and the friend-decline " +
                  "cooldown was never persisted at all, before P1f either. The chat, report and moderation-action " +
                  "documents are not this family's: they are retention questions of their own and stay where " +
                  "they are. The attraction model version is settings, not entity state, and stays in the " +
                  "snapshot.");
        logger?.LogInformation(
            "World load: {RelationshipCount} relationships ({EndedRelationships} ended, not restored) and " +
            "{EdgeCount} social edges / {RequestCount} requests / {RestrictionCount} restrictions built from " +
            "their documents (the snapshot's {SnapshotRelationships}/{SnapshotSocialEdges}/" +
            "{SnapshotSocialRequests}/{SnapshotSocialRestrictions} record(s) were not read)",
            relationships.Count,
            endedRelationships,
            social.Edges.Count,
            social.Requests.Count,
            social.Restrictions.Count,
            snapshotRelationships,
            snapshotSocialEdges,
            snapshotSocialRequests,
            snapshotSocialRestrictions);
        notes.Add($"companies: {companies.Count} company/ies, {offices.Count} office(s), {postings.Count} " +
                  $"posting(s), {applications.Count} application(s) and {loans.Count} loan(s) built from their " +
                  $"documents; the snapshot's {snapshotCompanies}/{snapshotOffices}/{snapshotPostings}/" +
                  $"{snapshotApplications}/{snapshotLoans} record(s) were not read; {derivedSeats} office seat " +
                  $"count(s) derived from the loaded postings and employees");
        notes.Add("companies: the blob's companies, offices, postings, applications and loans collections are still " +
                  "written and are no longer read at load (P1g; P2 removes them from the save schema). An office's " +
                  "SeatsUsed is DERIVED at load from the loaded postings' open seats and the loaded employees, " +
                  "exactly as OfficeSeatAccounting.RefreshUsedSeats derives it on every tick that moves a seat, so " +
                  "it is not a column. A posting's IsClosed is DERIVED as OpenSeats == 0 — the three writers that " +
                  "set it set it when the count reached zero, and every use site reads the two together — and its " +
                  "OpenPosition entities are DERIVED from that count, one per open seat, which is what the restore " +
                  "already created. A company's Balance is DERIVED as a fold of its ledger legs, and its " +
                  "RevenueThisCycle / WagesThisCycle / CostsThisCycle / InterestPaidThisCycle are folds of the " +
                  "facts that move them, reset by corporate_tax_assessed's after-values. PendingRevenue stays in " +
                  "the snapshot on purpose: it is COMPANY-scoped (EconomyContext keys it by company) but it is a " +
                  "transient buffer of consumer demand settled every pay cycle, and stating it per sale would add " +
                  "one fact per purchase to a log that empties the buffer again a cycle later (P2 debt).");

        notes.Add($"family: {pregnancies.Count} pregnancy/pregnancies, {trusts.Count} trust(s), {stateCare.Count} " +
                  $"state-care placement(s) and {invitations.Count} family invitation(s) built from their documents; " +
                  $"the snapshot's {snapshotPregnancies}/{snapshotTrusts}/{snapshotStateCare}/" +
                  $"{snapshotInvitations} record(s) were not read " +
                  $"({droppedPregnancies} resolved pregnancy/pregnancies and {droppedInvitations} invitation(s) were " +
                  "folded but not restored)");
        notes.Add("family: the blob's pregnancies, trusts, stateCare and familyInvitations collections are still " +
                  "written and are no longer read at load (P1n; P2 removes them from the save schema). A pregnancy's " +
                  "ReadyToBirth status is DERIVED at load from DueTick — the same comparison PregnancySystem sets it " +
                  "with and BirthSystem births it on — and an invitation's expiry is not a status at all: every reader " +
                  "compares tick > ExpiresTick, so the document carries the deadline and the load restores the status a " +
                  "fact stated. A trust's BalanceCents is the fold of the ledger legs the trust is a party to, exactly " +
                  "as a company's balance is (P1g).");
        notes.Add($"estates: {estateQueue.Count} queued settlement(s) built from EstateDocument, {snapshotEstateQueue} " +
                  "snapshot record(s) not read; the blob's estateQueue collection is still written and is no longer " +
                  "read at load (P1n; P2 removes it).");
        notes.Add($"players: {playerProfiles.Count} profile(s) built from the players' own PlayerDocuments, " +
                  $"{snapshotPlayerProfiles} snapshot profile record(s) not read, {derivedProfileTraits} with the last " +
                  "life's traits derived from its GenosDocument; the blob's playerProfiles collection is still " +
                  "written and is no longer read at load (P1n; P2 removes it). PlayerLives and " +
                  "PlayerRelationshipInvitations are NOT in this family and are still read from the snapshot.");
        notes.Add("mortality: the mortality log is world-scoped history, not entity state and not a per-entity " +
                  "document — every field of a record is restated by genos_died — but the population metrics and " +
                  "/api/simulation/lifecycle read it at load, so it stays in the snapshot's non-entity half and P2 " +
                  "cannot drop it until the metrics fold the death facts instead.");
        logger?.LogInformation(
            "World load: {PregnancyCount} pregnancies, {TrustCount} trusts, {StateCareCount} state-care placements, " +
            "{InvitationCount} family invitations, {EstateCount} queued estates and {ProfileCount} player profiles " +
            "built from their documents (the snapshot's {SnapshotPregnancies}/{SnapshotTrusts}/{SnapshotStateCare}/" +
            "{SnapshotInvitations}/{SnapshotEstates}/{SnapshotProfiles} record(s) were not read)",
            pregnancies.Count,
            trusts.Count,
            stateCare.Count,
            invitations.Count,
            estateQueue.Count,
            playerProfiles.Count,
            snapshotPregnancies,
            snapshotTrusts,
            snapshotStateCare,
            snapshotInvitations,
            snapshotEstateQueue,
            snapshotPlayerProfiles);

        foreach (var line in WorldLoadCoverage.Describe())
            notes.Add("coverage " + line);

        logger?.LogInformation(
            "World load: {GenosCount} genoses built from their documents (the snapshot's {SnapshotGenos} " +
            "genos record(s) were not read), {HouseholdCount} households and {MemberCount} memberships built " +
            "from their documents (the snapshot's {SnapshotHouseholds}/{SnapshotMembers} record(s) were not " +
            "read), {CompanyCount} companies, {OfficeCount} offices, {PostingCount} postings, {ApplicationCount} " +
            "applications and {LoanCount} loans built from their documents; the coverage guard passed",
            genoses.Count,
            snapshotGenoses,
            households.Count,
            householdMembers.Count,
            snapshotHouseholds,
            snapshotHouseholdMembers,
            companies.Count,
            offices.Count,
            postings.Count,
            applications.Count,
            loans.Count);

        return new WorldLoadResult(snapshot, notes);
    }

    /// <summary>
    /// Builds the households and memberships the engine restores, from the projection documents alone (P1d).
    /// The snapshot supplies nothing here except the set of ids it thinks exist: a household or membership the
    /// blob lists and the projection does not is a <b>refusal</b>, because the blob is no longer a carrier and
    /// silently dropping the entity would be the failure §3.4 exists to prevent.
    /// </summary>
    /// <returns>
    /// The households, the membership edges flattened out of their member lists, and the count of households
    /// that cannot be restored at all because every member has left (see the note on that case below).
    /// </returns>
    private static (List<PersistedHousehold> Households, List<PersistedHouseholdMember> Members, int NotRestored)
        BuildHouseholds(
            PersistedWorldState snapshot,
            IReadOnlyList<HouseholdDocument> documents,
            IReadOnlyDictionary<long, GenosDocument> genoses,
            List<string> notes)
    {
        var byNetworkId = IndexByNetworkId(documents, document => document.NetworkId, notes, "HouseholdDocument");

        var households = new List<PersistedHousehold>(byNetworkId.Count);
        var members = new List<PersistedHouseholdMember>();
        var notRestored = 0;

        foreach (var document in byNetworkId.Values.OrderBy(document => document.NetworkId))
        {
            var entity = DescribeHousehold(document.NetworkId);

            if (document.NetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "household", entity, "NetworkId", "its projection document carries no network id");
            }

            // A tick of 0 is not a missing fact: a world is generated at its epoch (SimulationEngine.WorldEpoch
            // is 0), so every household of a fresh world is formed at tick 0. That a household_formed created
            // this document is not checked here because it cannot be otherwise — the projection creates a
            // document only there.
            if (document.Members.Count == 0 && document.HeadNetworkId == 0)
            {
                // Not a refusal, and not a default: an emptied household keeps no head and no unit — every
                // member left and the simulation moved it out — so there is nothing to rebuild and nothing in
                // the world that could revive it. Counted rather than restored, which is what the restore did
                // with it before, now stated instead of silent.
                notRestored++;
                continue;
            }

            if (document.Members.Count > 0 && document.HeadNetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "household", entity, "HouseholdHead",
                    "it has members and no head: household_formed and household_head_changed state the head, and " +
                    "a household whose pooled cash is paid from nobody cannot be restored");
            }

            if (document.HeadNetworkId != 0 && !genoses.ContainsKey(document.HeadNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "household", entity, "HouseholdHead",
                    $"its head #{document.HeadNetworkId} has no GenosDocument, so the head entity it names " +
                    "cannot be built");
            }

            foreach (var member in document.Members)
            {
                if (member.GenosNetworkId == 0)
                {
                    throw new WorldLoadCoverageException(
                        "household membership", entity, "HouseholdMember",
                        "a member of its list carries no genos network id");
                }

                if (!genoses.ContainsKey(member.GenosNetworkId))
                {
                    throw new WorldLoadCoverageException(
                        "household membership",
                        $"#{member.GenosNetworkId} in household #{document.NetworkId}",
                        "HouseholdMember",
                        "the member's genos has no GenosDocument, so the genos the membership belongs to cannot " +
                        "be built — the membership would be attached to nothing");
                }

                members.Add(new PersistedHouseholdMember
                {
                    GenosNetworkId = (ulong)member.GenosNetworkId,
                    HouseholdNetworkId = (ulong)document.NetworkId,
                    Role = member.Role
                });
            }

            households.Add(ToPersisted(document));
        }

        foreach (var record in snapshot.Households)
        {
            if (byNetworkId.ContainsKey((long)record.NetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "household",
                DescribeHousehold((long)record.NetworkId),
                "every component",
                "the world snapshot lists this household and the projection has no HouseholdDocument for it. " +
                "Since P1d a household is loaded from its document alone — the snapshot is written but not " +
                "read — so a household with no document cannot be built at all");
        }

        foreach (var record in snapshot.HouseholdMembers)
        {
            if (byNetworkId.ContainsKey((long)record.HouseholdNetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "household membership",
                $"#{record.GenosNetworkId} in household #{record.HouseholdNetworkId}",
                "HouseholdMember",
                "the world snapshot lists this membership and the projection has no HouseholdDocument for the " +
                "household it belongs to, so there is no entity to attach the membership to");
        }

        if (notRestored > 0)
        {
            notes.Add($"households: {notRestored} household(s) have no members and no head and are not " +
                      "restored (an emptied household holds no unit and no membership to rebuild)");
        }

        return (households, members, notRestored);
    }

    /// <summary>
    /// Builds the properties, units and household meters the engine restores, from the projection documents
    /// alone (P1e). The snapshot supplies nothing here except the set of ids it thinks exist: a property or a
    /// unit the blob lists and the projection does not is a <b>refusal</b>, because the blob is no longer a
    /// carrier.
    ///
    /// <para>
    /// <b>Two unit components and one property component are derived here, on purpose.</b>
    /// <c>HousingUnit.IsVacant</c> and <c>HousingUnit.OccupantCount</c> are membership functions of the
    /// household documents — a unit is vacant exactly when no household's tenancy names it, and its occupant
    /// count is that household's member count — and <c>Property.UnitCount</c> is the number of unit documents
    /// that name the property. That is the same derivation <c>HousingRegistry.Rebuild</c> performs on every
    /// restore (<c>RefreshVacancy</c>, <c>MoveIn</c>, and its per-property unit count), so no column is written
    /// for any of the three.
    /// </para>
    /// </summary>
    /// <returns>The properties, units and meters, and how many units are restored into the arrival reserve.</returns>
    private static (List<PersistedProperty> Properties, List<PersistedHousingUnit> Units,
        List<PersistedHouseholdMeter> Meters, int UnitsHeld) BuildHousing(
        PersistedWorldState snapshot,
        IReadOnlyList<PropertyDocument> propertyDocuments,
        IReadOnlyList<HousingUnitDocument> unitDocuments,
        IReadOnlyList<HouseholdMeterDocument> meterDocuments,
        IReadOnlyList<HouseholdDocument> householdDocuments,
        List<string> notes)
    {
        var propertiesById = IndexByNetworkId(propertyDocuments, document => document.NetworkId, notes, "PropertyDocument");
        var unitsById = IndexByNetworkId(unitDocuments, document => document.NetworkId, notes, "HousingUnitDocument");
        var householdsById = IndexByNetworkId(householdDocuments, document => document.NetworkId, notes, "HouseholdDocument");

        // ---- occupancy: derived from the household documents, not carried by the unit's ------------------
        var householdByUnit = new Dictionary<long, HouseholdDocument>(unitsById.Count);
        foreach (var household in householdsById.Values)
        {
            if (household.UnitNetworkId == 0)
                continue;

            if (!unitsById.ContainsKey(household.UnitNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "household",
                    DescribeHousehold(household.NetworkId),
                    "Tenancy",
                    $"it names unit #{household.UnitNetworkId} and the projection has no HousingUnitDocument for " +
                    "it, so the unit its tenancy holds cannot be built");
            }

            householdByUnit[(long)household.UnitNetworkId] = household;
        }

        // ---- properties ---------------------------------------------------------------------------------
        var unitCountByProperty = new Dictionary<long, int>(propertiesById.Count);
        foreach (var unit in unitsById.Values)
            unitCountByProperty[unit.PropertyNetworkId] = unitCountByProperty.GetValueOrDefault(unit.PropertyNetworkId) + 1;

        var properties = new List<PersistedProperty>(propertiesById.Count);
        foreach (var document in propertiesById.Values.OrderBy(document => document.NetworkId))
        {
            var entity = DescribeProperty(document.NetworkId);

            if (document.NetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "property", entity, "NetworkId", "its projection document carries no network id");
            }

            if (string.IsNullOrWhiteSpace(document.Name))
            {
                throw new WorldLoadCoverageException(
                    "property", entity, "PropertyName", "its projection document carries no name");
            }

            properties.Add(new PersistedProperty
            {
                NetworkId = (ulong)document.NetworkId,
                OwnerNetworkId = (ulong)document.OwnerNetworkId,
                Name = document.Name,
                District = document.District,
                // derived: one per unit document that names this property
                UnitCount = unitCountByProperty.GetValueOrDefault(document.NetworkId),
                Condition = document.Condition,
                Neighbourhood = document.NeighbourhoodScore,
                MonthlyUpkeepCents = document.MonthlyUpkeepCents,
                IsShelter = document.IsShelter
            });
        }

        foreach (var record in snapshot.Properties)
        {
            if (propertiesById.ContainsKey((long)record.NetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "property",
                DescribeProperty((long)record.NetworkId),
                "every component",
                "the world snapshot lists this property and the projection has no PropertyDocument for it. " +
                "Since P1e a property is loaded from its document alone — the snapshot is written but not " +
                "read — so a property with no document cannot be built at all");
        }

        // ---- units --------------------------------------------------------------------------------------
        var units = new List<PersistedHousingUnit>(unitsById.Count);
        var unitsHeld = 0;
        foreach (var document in unitsById.Values.OrderBy(document => document.NetworkId))
        {
            var entity = DescribeUnit(document.NetworkId, document.UnitNumber);

            if (document.NetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "housing unit", entity, "NetworkId", "its projection document carries no network id");
            }

            if (document.PropertyNetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "housing unit", entity, "HousingUnit.Property",
                    "its projection document names no property, so the property entity its `Property` " +
                    "reference needs cannot be resolved");
            }

            if (!propertiesById.ContainsKey(document.PropertyNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "housing unit", entity, "HousingUnit.Property",
                    $"its property #{document.PropertyNetworkId} has no PropertyDocument, so the property entity " +
                    "it belongs to cannot be built");
            }

            householdByUnit.TryGetValue(document.NetworkId, out var occupant);
            if (document.IsHeldForArrival)
                unitsHeld++;

            units.Add(new PersistedHousingUnit
            {
                NetworkId = (ulong)document.NetworkId,
                PropertyNetworkId = (ulong)document.PropertyNetworkId,
                UnitNumber = document.UnitNumber,
                Tier = document.Tier,
                Capacity = document.Capacity,
                BaseRentCents = document.BaseRentCents,
                Condition = document.Condition,
                OwnerNetworkId = (ulong)document.OwnerNetworkId,
                PurchasePriceCents = document.PurchasePriceCents,
                IsCondemned = document.IsCondemned,
                IsHeldForArrival = document.IsHeldForArrival,

                // derived from the household documents: the tenancy names the unit, the household's member
                // count is the occupancy, and a unit no household names is vacant
                IsVacant = occupant is null,
                OccupantCount = occupant?.MemberCount ?? 0
            });
        }

        foreach (var record in snapshot.HousingUnits)
        {
            if (unitsById.ContainsKey((long)record.NetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "housing unit",
                DescribeUnit((long)record.NetworkId, record.UnitNumber),
                "every component",
                "the world snapshot lists this unit and the projection has no HousingUnitDocument for it. " +
                "Since P1e a unit is loaded from its document alone — the snapshot is written but not read — " +
                "so a unit with no document cannot be built at all");
        }

        // ---- household meters ---------------------------------------------------------------------------
        var meters = new List<PersistedHouseholdMeter>(meterDocuments.Count);
        foreach (var document in meterDocuments.OrderBy(document => document.HouseholdNetworkId))
        {
            if (document.HouseholdNetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "household meter", "#0", "NetworkId", "its projection document carries no household network id");
            }

            if (!householdsById.ContainsKey(document.HouseholdNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "household meter",
                    DescribeHousehold(document.HouseholdNetworkId),
                    "HouseholdMeter",
                    "it names a household with no HouseholdDocument, so the entity the meter is a component of " +
                    "cannot be built — the fold deletes a dissolved household's meter, so this meter names no " +
                    "household the world has");
            }

            meters.Add(new PersistedHouseholdMeter
            {
                HouseholdNetworkId = (ulong)document.HouseholdNetworkId,
                WaterUsage = document.WaterUsage,
                ElectricityUsage = document.ElectricityUsage,
                WaterLevel = document.WaterLevel,
                ElectricityLevel = document.ElectricityLevel,
                ArrearsCents = document.ArrearsCents,
                LastReadingTick = document.LastReadingTick,
                ConsecutivePoorMonths = document.ConsecutivePoorMonths,
                LastCutOffTick = document.LastCutOffTick
            });
        }

        return (properties, units, meters, unitsHeld);
    }

    /// <summary>
    /// The document → <see cref="PersistedHousehold"/> mapping: every field the engine's restore reads, from
    /// the column its fact folded into. Nothing is read from the snapshot here.
    /// </summary>
    private static PersistedHousehold ToPersisted(HouseholdDocument document) => new()
    {
        NetworkId = (ulong)document.NetworkId,
        HeadNetworkId = (ulong)document.HeadNetworkId,
        UnitNetworkId = (ulong)document.UnitNetworkId,
        Tenure = document.Tenure,
        MonthlyRentCents = document.MonthlyRentCents,
        MoveInTick = document.MoveInTick,

        // the arrears and the ladder (rent_*, utility_*, tenant_notice_issued, player_arrears_paid,
        // household_arrears_settled, tenancy_started, tenant_evicted)
        ArrearsCycles = document.ArrearsCycles,
        RentArrearsCents = document.RentArrearsCents,
        UtilityArrearsCents = document.UtilityArrearsCents,
        DebtCents = document.DebtCents,
        LastRentTick = document.LastRentTick,
        LastUtilityTick = document.LastUtilityTick,
        NoticeStage = document.NoticeStage,
        NoticeStartedTick = document.NoticeStartedTick,
        CureDeadlineTick = document.CureDeadlineTick,

        // the move counters (household_moved, household_overburden_recorded)
        LastMoveTick = document.LastMoveTick,
        OverburdenMonths = document.OverburdenMonths,

        // the meter's service level the utility facts state, until P1e owns the meter
        NoUtilities = document.NoUtilities,

        // derived: HouseholdRegistry.MemberCount counts exactly this list
        MemberCount = document.MemberCount
    };

    /// <summary>
    /// Builds the genoses the engine restores, from the projection documents alone (P1c). The snapshot
    /// supplies nothing here except the set of ids it thinks exist: a genos the blob lists and the projection
    /// does not is a <b>refusal</b>, because the blob is no longer a carrier and silently dropping the entity
    /// would be the failure §3.4 exists to prevent.
    /// </summary>
    private static List<PersistedGenos> BuildGenoses(
        PersistedWorldState snapshot,
        IReadOnlyDictionary<long, GenosDocument> documents,
        List<string> notes,
        out int derivedTraits,
        out int uncheckpointed)
    {
        derivedTraits = 0;
        uncheckpointed = 0;

        var genoses = new List<PersistedGenos>(documents.Count);
        var seen = new HashSet<long>(documents.Count);

        foreach (var document in documents.Values)
        {
            var entity = DescribeGenos(document.NetworkId, document.Name);

            if (document.NetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "genos", entity, "NetworkId", "its projection document carries no network id");
            }

            if (string.IsNullOrWhiteSpace(document.Name))
            {
                throw new WorldLoadCoverageException(
                    "genos", entity, "GenName", "its projection document carries no name");
            }

            if (document.CheckpointTick <= 0)
            {
                // Not a refusal: a genos created (or born) after the last checkpoint has no checkpoint rows
                // yet, and the creation fact states the volatile state creation gave it — full needs, no
                // action, the spawn position. It is a bounded, stated staleness of under one cadence
                // (§3.3), not a default standing in for a value nobody produced.
                uncheckpointed++;
            }

            if (!document.TraitsMigrated)
                derivedTraits++;

            genoses.Add(ToPersisted(document));
            seen.Add(document.NetworkId);
        }

        foreach (var record in snapshot.Genoses)
        {
            var networkId = (long)record.NetworkId;
            if (seen.Contains(networkId))
                continue;

            throw new WorldLoadCoverageException(
                "genos",
                DescribeGenos(networkId, record.Name),
                "every component",
                "the world snapshot lists this genos and the projection has no GenosDocument for it. " +
                "Since P1c a genos is loaded from its document and the checkpoint alone — the snapshot is " +
                "written but not read — so a genos with no document cannot be built at all");
        }

        if (genoses.Count != documents.Count)
            notes.Add($"GenosDocument: {documents.Count - genoses.Count} document(s) could not be built");

        return genoses;
    }

    /// <summary>
    /// The document → <see cref="PersistedGenos"/> mapping: every field the engine's restore reads, from the
    /// column its fact folded into. Nothing is read from the snapshot here.
    /// </summary>
    private static PersistedGenos ToPersisted(GenosDocument document)
    {
        return new PersistedGenos
        {
            NetworkId = (ulong)document.NetworkId,
            Name = document.Name,
            Age = document.Age,

            // the checkpoint
            Hunger = document.Hunger,
            Energy = document.Energy,
            Hygiene = document.Hygiene,
            Bladder = document.Bladder,
            ActionType = document.CurrentAction,
            TimeRemaining = document.ActionTimeRemaining,
            X = document.X,
            Y = document.Y,
            HasTilePosition = document.HasTilePosition,
            TileX = document.TileX,
            TileY = document.TileY,
            SubTileX = document.SubTileX,
            SubTileY = document.SubTileY,
            HasMoveTarget = document.HasMoveTarget,
            MoveTargetX = document.MoveTargetX,
            MoveTargetY = document.MoveTargetY,
            MoveFromX = document.MoveFromX,
            MoveFromY = document.MoveFromY,
            MoveToX = document.MoveToX,
            MoveToY = document.MoveToY,
            MoveProgress = document.MoveProgress,

            // traits and appearance (genos_created / birth_recorded / appearance facts)
            TraitsMigrated = document.TraitsMigrated,
            AppearanceMigrated = document.AppearanceMigrated,
            Sex = document.Sex,
            Temperament = document.Temperament,
            Aptitude = document.Aptitude,
            Morphotype = document.Morphotype,
            Handedness = document.Handedness,
            HeightPotential = document.HeightPotential,
            EyeColor = document.EyeColorTrait,
            HairColor = document.HairColorTrait,
            SkinTone = document.SkinToneTrait,
            FaceShape = document.FaceShapeTrait,
            AppearanceVersion = document.AppearanceVersion ?? 1,

            // birth linkage
            BirthPregnancyNetworkId = (ulong)document.BirthPregnancyNetworkId,
            BirthTick = document.BirthTick,

            // lifecycle
            Stage = document.Stage,
            AgeTicks = document.AgeTicks,
            StageEnteredTick = document.StageEnteredTick,
            StageCause = document.StageCause,
            LastAgedTick = document.LastAgedTick,
            MaxAgeFlagged = document.MaxAgeFlagged,
            IsDead = document.IsDead,
            DeathTick = document.DeathTick,
            DeathCause = document.DeathCause,

            // health
            HealthValue = document.Health,
            HealthDeclineRate = document.HealthDeclineRate,
            HealthLastCareTick = document.HealthLastCareTick,
            ChronicConditions = document.ChronicConditions,

            // schooling
            SkillProgramming = document.SkillProgramming,
            SkillArt = document.SkillArt,
            SkillCooking = document.SkillCooking,
            SkillMedical = document.SkillMedical,
            SkillEngineering = document.SkillEngineering,
            SkillSales = document.SkillSales,
            EnrollmentSchoolNetworkId = (ulong)document.EnrollmentSchoolNetworkId,
            EnrollmentAttendance = document.EnrollmentAttendance,
            EnrollmentMonths = document.EnrollmentMonths,
            IsUnenrolled = document.IsUnenrolled,

            // money
            HasWallet = document.HasWallet,
            WalletBalanceCents = document.WalletCents,
            SavingsBalanceCents = document.SavingsCents,

            // consumption and pension
            UnmetDemandCents = document.UnmetDemandCents,
            LastSpendCents = document.LastCycleSpentCents,
            ConsumptionLifetimeCents = document.ConsumptionLifetimeCents,
            PensionEmployeeCents = document.PensionEmployeeCents,
            PensionEmployerCents = document.PensionEmployerCents,
            PensionCycles = document.PensionCycles,

            // employment
            EmployerNetworkId = (ulong)document.EmployerNetworkId,
            OfficeNetworkId = (ulong)document.OfficeNetworkId,
            WorkOfficeNetworkId = (ulong)document.OfficeNetworkId,
            Position = document.Position,
            SalaryCents = document.SalaryCents,
            Seniority = document.Seniority,
            HiredAtTick = document.HiredAtTick,
            WagePaidDay = document.WagePaidDay,
            EmploymentAttendance = document.EmploymentAttendance,
            EmploymentPerformance = document.EmploymentPerformance,
            EmploymentTenureCycles = document.EmploymentTenureCycles,
            EmploymentWarnings = document.EmploymentWarnings,
            EmploymentShiftsCompleted = document.EmploymentShiftsCompleted,
            EmploymentShiftsExpected = document.EmploymentShiftsExpected,
            EmploymentInterruptions = document.EmploymentInterruptions,
            EmploymentConsecutiveLowMonths = document.EmploymentConsecutiveLowMonths,
            EmploymentHighPerformanceMonths = document.EmploymentHighPerformanceMonths,
            EmploymentLastReviewTick = document.EmploymentLastReviewTick,

            // the open shift (checkpoint) and the claim an ended employment leaves (payroll facts)
            IsAtWork = document.IsAtWork,
            ShiftTicksRemaining = document.ShiftTicksRemaining,
            LastShiftStartTick = document.LastShiftStartTick,
            LastShiftEndTick = document.LastShiftEndTick,
            WorkShiftsCompleted = document.EmploymentShiftsCompleted,
            WorkShiftsInterrupted = document.EmploymentInterruptions,
            ClaimCompanyNetworkId = (ulong)document.ClaimCompanyNetworkId,
            UnpaidGrossCents = document.UnpaidGrossCents,
            UnpaidNetCents = document.UnpaidNetCents,
            SeveranceCents = document.SeveranceCents,
            ClaimCycles = document.ClaimCycles,
            ClaimFirstTick = document.ClaimFirstTick,

            // retirement and unemployment
            RetirementMonthlyCents = document.RetirementMonthlyCents,
            RetirementStartedTick = document.RetirementStartedTick,
            RetirementReduced = document.RetirementReduced,
            RetirementMeansTested = document.RetirementMeansTested,
            RetirementFund = document.RetirementFund,
            UnemploymentStartedTick = document.UnemploymentStartedTick,
            UnemploymentBenefitCents = document.UnemploymentBenefitCents,
            UnemploymentCyclesClaimed = document.UnemploymentCyclesClaimed,
            UnemploymentMaxCycles = document.UnemploymentMaxCycles,
            UnemploymentEligible = document.UnemploymentEligible,
            UnemploymentUnpaidCycles = document.UnemploymentUnpaidCycles,

            // player control and the job search
            PlayerId = document.PlayerId,
            IsLookingForWork = document.IsLookingForWork,
            DesiredSalaryCents = document.DesiredSalaryCents
        };
    }

    /// <summary>
    /// Builds the relationship edges the engine restores, from <see cref="RelationshipDocument"/> alone (P1f).
    /// Two existing facts state the whole component — <c>relationship_formed</c> (which the engine also emits for
    /// a change, so a Partner → ExPartner transition arrives through it) and <c>relationship_ended</c> — so
    /// nothing in this family had to be emitted for it.
    ///
    /// <para>
    /// <b><c>EndedTick</c> is the live/ended answer, and the document is what makes that true.</b> The projection
    /// writes it only in <c>relationship_ended</c>, so it is null exactly when the edge is live — a live
    /// <c>ExPartner</c> edge included, because a pairing's ending is a <c>relationship_formed</c> with the new kind
    /// and since-tick, not an ending of the edge. The <i>blob</i> is where that tick is ambiguous (the capture gave
    /// a live <c>ExPartner</c> edge its since-tick there), and this load no longer reads the blob. An ended edge is
    /// history: the graph destroyed the entity when it ended, and the snapshot never carried it either.
    /// </para>
    /// </summary>
    /// <returns>The live edges, and how many ended edges were folded but not restored.</returns>
    private static (List<PersistedRelationship> Relationships, int Ended) BuildRelationships(
        PersistedWorldState snapshot,
        IReadOnlyList<RelationshipDocument> documents,
        IReadOnlyDictionary<long, GenosDocument> genoses,
        List<string> notes)
    {
        var relationships = new List<PersistedRelationship>(documents.Count);
        var seen = new HashSet<long>(documents.Count);
        var ended = 0;

        foreach (var document in documents.OrderBy(document => document.RelationshipNetworkId))
        {
            var entity = $"#{document.RelationshipNetworkId}";

            if (document.RelationshipNetworkId == 0)
            {
                throw new WorldLoadCoverageException(
                    "relationship", entity, "NetworkId", "its projection document carries no network id");
            }

            seen.Add(document.RelationshipNetworkId);

            if (document.EndedTick is not null)
            {
                // Not restored, and not a refusal: the edge is over, the graph destroyed its entity when it
                // ended, and the snapshot never carried an ended edge either.
                ended++;
                continue;
            }

            if (string.IsNullOrWhiteSpace(document.Kind))
            {
                throw new WorldLoadCoverageException(
                    "relationship", entity, "Relationship.Kind",
                    "its projection document carries no kind, and relationship_formed always states one");
            }

            if (string.IsNullOrWhiteSpace(document.Source))
            {
                throw new WorldLoadCoverageException(
                    "relationship", entity, "Relationship.Source",
                    "its projection document carries no source, and relationship_formed always states one");
            }

            if (!genoses.ContainsKey(document.FromGenosNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "relationship", entity, "Relationship.From",
                    $"it names genos #{document.FromGenosNetworkId} and the projection has no GenosDocument for it, " +
                    "so the entity the edge starts at cannot be built");
            }

            if (!genoses.ContainsKey(document.ToGenosNetworkId))
            {
                throw new WorldLoadCoverageException(
                    "relationship", entity, "Relationship.To",
                    $"it names genos #{document.ToGenosNetworkId} and the projection has no GenosDocument for it, " +
                    "so the entity the edge ends at cannot be built");
            }

            relationships.Add(new PersistedRelationship
            {
                NetworkId = (ulong)document.RelationshipNetworkId,
                FromGenosNetworkId = (ulong)document.FromGenosNetworkId,
                ToGenosNetworkId = (ulong)document.ToGenosNetworkId,
                Kind = document.Kind,
                Source = document.Source,

                // The formed fact always states the edge's current since-tick — a change re-states it — so this
                // is the same value the restore derives from the snapshot's SinceTick/EndedTick pair.
                SinceTick = document.SinceTick,
                EndedTick = document.EndedTick
            });
        }

        foreach (var record in snapshot.Relationships)
        {
            if (seen.Contains((long)record.NetworkId))
                continue;

            throw new WorldLoadCoverageException(
                "relationship",
                $"#{record.NetworkId} ({record.Kind} #{record.FromGenosNetworkId}→#{record.ToGenosNetworkId})",
                "every component",
                "the world snapshot lists this edge and the projection has no RelationshipDocument for it. Since " +
                "P1f a relationship is loaded from its document alone — the snapshot is written but not read — so " +
                "an edge with no document cannot be built at all");
        }

        if (ended > 0)
        {
            notes.Add($"relationships: {ended} edge(s) were ended by a fact and are not restored (history, not " +
                      "world state)");
        }

        return (relationships, ended);
    }

    /// <summary>What <see cref="BuildSocial"/> produces: the four collections the restore hands the graph and the
    /// privacy registry.</summary>
    private readonly record struct SocialState(
        List<PersistedSocialEdge> Edges,
        List<PersistedSocialRequest> Requests,
        List<PersistedSocialSettings> Settings,
        List<PersistedSocialRestriction> Restrictions);

    /// <summary>
    /// Builds the player-keyed social state from its documents alone (P1f): the edges and privacy settings off
    /// each player's <see cref="PlayerDocument"/>, the requests off <see cref="SocialRequestDocument"/> and the
    /// restrictions off <see cref="SocialRestrictionDocument"/>. The snapshot supplies nothing here except the set
    /// of players it knows — a social fact naming a player nothing in the world names is a <b>refusal</b>, the
    /// same contract P1d and P1e apply to their entities, because the blob's social collections are no longer a
    /// carrier and silently dropping the row would be the failure §3.4 exists to prevent.
    ///
    /// <para>
    /// <b>"Known player" means</b> a player the world's registry names (<c>PersistedWorldState.PlayerProfiles</c>,
    /// which <c>RestorePlayers</c> still restores) or a player the projection wrote a document for. The second
    /// half is not a loophole: an edge fact creates its sender's document, so a player who exists only in the
    /// social graph is still a player the store states.
    /// </para>
    /// </summary>
    private static SocialState BuildSocial(
        PersistedWorldState snapshot,
        IReadOnlyList<PlayerDocument> playerDocuments,
        IReadOnlyList<SocialRequestDocument> requestDocuments,
        IReadOnlyList<SocialRestrictionDocument> restrictionDocuments,
        List<string> notes)
    {
        var known = new HashSet<string>(StringComparer.Ordinal);
        foreach (var profile in snapshot.PlayerProfiles)
        {
            if (!string.IsNullOrWhiteSpace(profile.PlayerId))
                known.Add(profile.PlayerId);
        }

        foreach (var document in playerDocuments)
        {
            if (!string.IsNullOrWhiteSpace(document.Id))
                known.Add(document.Id);
        }

        var edges = new List<PersistedSocialEdge>();
        var settings = new List<PersistedSocialSettings>();

        foreach (var document in playerDocuments.OrderBy(document => document.Id, StringComparer.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(document.Id))
            {
                throw new WorldLoadCoverageException(
                    "player social state", "(a document with no id)", "NetworkId",
                    "a PlayerDocument carries no player id, so neither its settings nor its edges can be named");
            }

            if (document.SocialSettingsRecorded)
            {
                settings.Add(new PersistedSocialSettings
                {
                    PlayerId = document.Id,
                    ShowDisplayName = document.ShowDisplayName,
                    AllowNearbyForNonFriends = document.AllowNearbyForNonFriends,
                    FriendsOnlyMessages = document.FriendsOnlyMessages
                });
            }

            foreach (var edge in document.SocialEdges)
            {
                var described = $"{document.Id}→{edge.ToPlayerId} ({edge.Kind})";

                if (string.IsNullOrWhiteSpace(edge.ToPlayerId) || string.IsNullOrWhiteSpace(edge.Kind))
                {
                    throw new WorldLoadCoverageException(
                        "social edge", described, "SocialEdge",
                        "the entry names no other player or no kind, and social_edge_formed always states both");
                }

                if (!known.Contains(edge.ToPlayerId))
                {
                    throw new WorldLoadCoverageException(
                        "social edge", described, "SocialEdge",
                        $"it names player '{edge.ToPlayerId}' and nothing in the world names that player — no " +
                        "player profile and no document — so the edge points at nobody");
                }

                if (!Enum.TryParse<Genelife.Social.SocialEdgeKind>(edge.Kind, out var kind))
                {
                    throw new WorldLoadCoverageException(
                        "social edge", described, "SocialEdge.Kind",
                        $"its kind '{edge.Kind}' is not a SocialEdgeKind, so the edge cannot be restored");
                }

                if (!Enum.TryParse<Genelife.Social.SocialEdgeSource>(edge.Source, out var source))
                {
                    throw new WorldLoadCoverageException(
                        "social edge", described, "SocialEdge.Source",
                        $"its source '{edge.Source}' is not a SocialEdgeSource, so the edge cannot be restored");
                }

                edges.Add(new PersistedSocialEdge
                {
                    FromPlayerId = document.Id,
                    ToPlayerId = edge.ToPlayerId,
                    Kind = kind,
                    SinceTick = edge.SinceTick,
                    Source = source
                });
            }
        }

        var requests = new List<PersistedSocialRequest>(requestDocuments.Count);
        foreach (var document in requestDocuments.OrderBy(document => document.CreatedTick))
        {
            if (document.Id == Guid.Empty)
            {
                throw new WorldLoadCoverageException(
                    "social request", "(a document with no id)", "SocialRequest.Id",
                    "a request document carries no request id, so no client answer could name it");
            }

            var described = $"{document.Id} ({document.FromPlayerId}→{document.ToPlayerId})";

            if (string.IsNullOrWhiteSpace(document.FromPlayerId) || string.IsNullOrWhiteSpace(document.ToPlayerId))
            {
                throw new WorldLoadCoverageException(
                    "social request", described, "SocialRequest",
                    "it names no sender or no addressee, and social_request_created always states both");
            }

            if (!known.Contains(document.FromPlayerId) || !known.Contains(document.ToPlayerId))
            {
                throw new WorldLoadCoverageException(
                    "social request", described, "SocialRequest",
                    "its parties are not both known to the world — no player profile and no document — so the " +
                    "request is between players who are not here");
            }

            if (!Enum.TryParse<Genelife.Social.SocialRequestKind>(document.Kind, out var kind))
            {
                throw new WorldLoadCoverageException(
                    "social request", described, "SocialRequest.Kind",
                    $"its kind '{document.Kind}' is not a SocialRequestKind");
            }

            if (!Enum.TryParse<Genelife.Social.SocialRequestStatus>(document.Status, out var status))
            {
                throw new WorldLoadCoverageException(
                    "social request", described, "SocialRequest.Status",
                    $"its status '{document.Status}' is not a SocialRequestStatus");
            }

            requests.Add(new PersistedSocialRequest
            {
                Id = document.Id,
                FromPlayerId = document.FromPlayerId,
                ToPlayerId = document.ToPlayerId,
                Kind = kind,
                Status = status,
                CreatedTick = document.CreatedTick,
                ExpiresTick = document.ExpiresTick
            });
        }

        var restrictions = new List<PersistedSocialRestriction>(restrictionDocuments.Count);
        foreach (var document in restrictionDocuments.OrderBy(document => document.CreatedTick))
        {
            if (document.Id == Guid.Empty)
            {
                throw new WorldLoadCoverageException(
                    "social restriction", "(a document with no id)", "SocialRestriction.ActionId",
                    "a restriction document carries no action id, so no lift could name it");
            }

            var described = $"{document.Id} on '{document.PlayerId}'";

            if (string.IsNullOrWhiteSpace(document.PlayerId))
            {
                throw new WorldLoadCoverageException(
                    "social restriction", described, "SocialRestriction.PlayerId",
                    "it names no player, so there is nobody to restrict");
            }

            if (!known.Contains(document.PlayerId))
            {
                throw new WorldLoadCoverageException(
                    "social restriction", described, "SocialRestriction",
                    $"it names player '{document.PlayerId}' and nothing in the world names that player");
            }

            restrictions.Add(new PersistedSocialRestriction
            {
                ActionId = document.Id,
                PlayerId = document.PlayerId,
                UntilTick = document.UntilTick,
                ChatBlocked = document.ChatBlocked,
                ActivityBlocked = document.ActivityBlocked,
                InvitationsBlocked = document.InvitationsBlocked,
                Reason = document.Reason,
                CreatedTick = document.CreatedTick
            });
        }

        if (edges.Count > 0 || requests.Count > 0 || restrictions.Count > 0 || settings.Count > 0)
        {
            notes.Add($"social: {edges.Count} edge(s) from {playerDocuments.Count} player document(s), " +
                      $"{settings.Count} with settings stated, {requests.Count} request(s) and " +
                      $"{restrictions.Count} restriction(s); expiry is derived from each document's deadline");
        }

        return new SocialState(edges, requests, settings, restrictions);
    }

    private static Dictionary<long, T> IndexByNetworkId<T>(
        IReadOnlyList<T> documents,
        Func<T, long> networkId,
        List<string> notes,
        string documentName)
    {
        var index = new Dictionary<long, T>(documents.Count);
        var collisions = 0;
        foreach (var document in documents)
        {
            if (!index.TryAdd(networkId(document), document))
                collisions++;
        }

        if (collisions > 0)
        {
            notes.Add($"{documentName}: {collisions} duplicate network id(s); the last document read wins");
            // Not a refusal: a duplicate is a projection bug, not a lost component — the loader still has
            // a value for every component, so refusing here would brick a loadable world.
        }

        return index;
    }

    private static string DescribeGenos(long networkId, string name) =>
        string.IsNullOrWhiteSpace(name) ? $"#{networkId}" : $"#{networkId} ({name})";

    private static string DescribeCompany(long networkId, string name) =>
        string.IsNullOrWhiteSpace(name) ? $"#{networkId}" : $"#{networkId} ({name})";

    private static string DescribeHousehold(long networkId) => $"#{networkId}";

    private static string DescribeProperty(long networkId) => $"#{networkId}";

    private static string DescribeUnit(long networkId, string? unitNumber) =>
        string.IsNullOrWhiteSpace(unitNumber) ? $"#{networkId}" : $"#{networkId} ({unitNumber})";
}
