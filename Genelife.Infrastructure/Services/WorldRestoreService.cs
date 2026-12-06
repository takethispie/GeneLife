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
/// <item>verify the company documents the same way they were verified in P1b;</item>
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
/// <b>One stated non-refusal on the meter.</b> A meter document is created by the household's first reading
/// (the generator emits one) and deleted when the household dissolves, so a meter with no household is a
/// refusal — but a <i>household</i> with no meter document is not. A household formed after the last reading
/// has never had one, and its meter is a fresh <c>Full/Full</c> one, which is what the restore already gives
/// it (<c>RestoreConsumption</c>'s bootstrap).
/// </para>
/// </summary>
public sealed class WorldRestoreService : IWorldLoader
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

        if (householdDocuments.Count == 0 && snapshotHouseholds > 0)
        {
            logger?.LogCritical(
                "World load: the world snapshot carries {HouseholdCount} households and there is not one " +
                "HouseholdDocument. Since P1d a household loads from its document alone, so this load " +
                "refuses: the inline projections have not run over this store.",
                snapshotHouseholds);
        }

        var companiesSnapshotOnly = 0;

        // ---- companies (unchanged since P1b: the document carries identity and account, the snapshot the rest)
        var companyIds = new HashSet<long>(snapshot.Companies.Select(company => (long)company.NetworkId));
        foreach (var id in companiesById.Keys)
            companyIds.Add(id);

        var companiesByNetworkId = new Dictionary<long, PersistedCompany>(snapshot.Companies.Count);
        foreach (var company in snapshot.Companies)
            companiesByNetworkId.TryAdd((long)company.NetworkId, company);

        foreach (var networkId in companyIds)
        {
            companiesByNetworkId.TryGetValue(networkId, out var record);
            companiesById.TryGetValue(networkId, out var document);
            var entity = DescribeCompany(networkId, document?.Name ?? record?.Name ?? string.Empty);

            if (record is null)
            {
                throw new WorldLoadCoverageException(
                    "company",
                    entity,
                    "CompanyAccount",
                    "the snapshot has no record of it and CompanyDocument carries no cycle counters, " +
                    "loss carry-forward or arrears-cycle history, so its account cannot be rebuilt");
            }

            if (document is null)
            {
                companiesSnapshotOnly++;
                logger?.LogWarning(
                    "World load: {Entity} is in the snapshot and has no projection document; loading it " +
                    "from the snapshot. The projection and the world save disagree about who exists.",
                    entity);
                continue;
            }

            if (string.IsNullOrWhiteSpace(document.Name))
            {
                throw new WorldLoadCoverageException(
                    "company", entity, "CompanyName", "its projection document carries no name");
            }
        }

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
        notes.Add($"companies: {snapshot.Companies.Count} snapshot record(s), {companyDocuments.Count} document(s), " +
                  $"{companiesSnapshotOnly} snapshot-only");

        foreach (var line in WorldLoadCoverage.Describe())
            notes.Add("coverage " + line);

        logger?.LogInformation(
            "World load: {GenosCount} genoses built from their documents (the snapshot's {SnapshotGenos} " +
            "genos record(s) were not read), {HouseholdCount} households and {MemberCount} memberships built " +
            "from their documents (the snapshot's {SnapshotHouseholds}/{SnapshotMembers} record(s) were not " +
            "read), {CompanyCount} companies; the coverage guard passed",
            genoses.Count,
            snapshotGenoses,
            households.Count,
            householdMembers.Count,
            snapshotHouseholds,
            snapshotHouseholdMembers,
            snapshot.Companies.Count);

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
