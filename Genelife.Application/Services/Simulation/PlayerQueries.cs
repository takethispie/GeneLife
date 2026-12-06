using System.Diagnostics;
using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Threading.Channels;
using Arch.Core;
using Arch.Core.Extensions;
using Genelife.Api.Appearance;
using Genelife.Api.Consumption;
using Genelife.Application.Causes;
using Genelife.Api.DTOs;
using Genelife.Api.Social;
using Genelife.Appearance;
using Genelife.Api.Persistence;
using Genelife.Api.Snapshots;
using Genelife.Api.Commands;
using Genelife.Api.Repositories;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
using Genelife.Consumption;
using Genelife.Components.Employment;
using Genelife.Components.Family;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Components.Player;
using Genelife.Components.Social;
using Genelife.Economy;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Housing;
using Genelife.Life;
using Genelife.Map;
using Genelife.Map.Store;
using Genelife.Map.Store.Commands;
using Genelife.Messages.Events;
using Genelife.Player;
using Genelife.Social;
using Genelife.Application.Systems;
using Genelife.Values;
using Microsoft.Extensions.Logging;

namespace Genelife.Api.Services;

/// <summary>
/// The player-facing read models: presence, appearance and causes, payslips,
/// interior plans, households, the overview/lives/life pages, invitations and the
/// action catalogue.
/// <para>
/// Assumes the caller holds the engine lock: every member is invoked from a
/// <c>SimulationEngine</c> lock scope, and this class never takes the lock itself.
/// </para>
/// </summary>
internal sealed class PlayerQueries
{
    private readonly SimulationEngine engine;

    public PlayerQueries(SimulationEngine engine) => this.engine = engine;

    private EconomyContext? economy => engine.EconomyUnlocked;
    private World? world => engine.WorldUnlocked;
    private SimulationClock clock => engine.ClockState;
    private long tick => engine.TickUnlocked;
    private NetworkIdRegistry networkIds => engine.NetworkIdsUnlocked;
    private PlayerRegistry playerRegistry => engine.PlayerRegistryUnlocked;

    private static ulong GetNetworkId(World world, Entity entity) => SimulationEngine.GetNetworkId(world, entity);
    private static ulong? NullableId(World world, Entity entity) => SimulationEngine.NullableId(world, entity);
    private static string Name(World world, Entity entity) => SimulationEngine.Name(world, entity);
    private static string HeadName(World world, Entity household) => SimulationEngine.HeadName(world, household);
    private RelationshipIndex relationshipIndex => engine.RelationshipIndexUnlocked;
    private PlayerActionService? playerActions => engine.PlayerActionsUnlocked;
    private RelationshipCache relationshipCache => engine.RelationshipCacheUnlocked;
    private PregnancyIndex pregnancyIndex => engine.PregnancyIndexUnlocked;
    private Genelife.Social.VenueService? venueService => engine.VenuesUnlocked;

    private IReadOnlyList<PlayerCommandResult> GetPlayerCommandAudit(string playerId, int take) => engine.GetPlayerCommandAudit(playerId, take);

    public PlayerPresenceDto? BuildPlayerPresence(string playerId)
    {
        if (world is null || string.IsNullOrWhiteSpace(playerId) ||
            !playerRegistry.TryGet(playerId, out var profile) ||
            profile.ControlledGenos == Entity.Null ||
            !world.IsAlive(profile.ControlledGenos) ||
            world.Has<Dead>(profile.ControlledGenos))
            return null;

        var genos = profile.ControlledGenos;
        var tile = world.Has<TilePosition>(genos) ? world.Get<TilePosition>(genos).Tile : default;
        Entity building = Entity.Null;
        world.Query(in new QueryDescription().WithAll<Placement>(),
            (Entity entity, ref Placement placement) =>
            {
                if (building == Entity.Null
                    && (placement.Covers(tile) || placement.Entry == tile))
                    building = entity;
            });

        var buildingId = building != Entity.Null ? GetNetworkId(world, building) : (ulong?)null;
        var inVenue = building != Entity.Null
            && world.Has<SocialVenue>(building)
            && venueService?.IsOccupant(playerId, building) == true;
        var appearance = AppearanceMapper.TryDerive(world, genos, out var descriptor)
            ? AppearanceMapper.ToDto(descriptor)
            : null;

        return new PlayerPresenceDto(
            playerId,
            world.Has<GenName>(genos) ? world.Get<GenName>(genos).Name : null,
            GetNetworkId(world, genos),
            tile.X,
            tile.Y,
            buildingId,
            inVenue ? PresenceState.InVenue.ToString() : PresenceState.Online.ToString(),
            appearance,
            tick);
    }

    public IReadOnlyList<PlayerPresenceDto> BuildPlayerPresence(IReadOnlyCollection<string> playerIds)
    {
        var rows = new List<PlayerPresenceDto>();
        foreach (var playerId in playerIds.OrderBy(id => id, StringComparer.Ordinal))
        {
            var presence = BuildPlayerPresence(playerId);
            if (presence is not null)
                rows.Add(presence);
        }
        return rows;
    }

    public AppearancePage BuildAppearancePage(int take = 100, int skip = 0, string? search = null)
    {
        if (world is null)
            return new AppearancePage(Array.Empty<AppearanceGenosStatus>(), 0);

        take = Math.Clamp(take, 1, 500);
        skip = Math.Max(0, skip);
        var rows = new List<AppearanceGenosStatus>();
        var query = new QueryDescription().WithAll<GenName, Traits, Alive>().WithNone<Dead>();

        world.Query(in query, (Entity entity, ref GenName name, ref Traits traits, ref Alive alive) =>
        {
            if (!string.IsNullOrWhiteSpace(search) &&
                !name.Name.Contains(search.Trim(), StringComparison.OrdinalIgnoreCase) &&
                !AppearanceMapper.StableKey(world, entity).ToString().Contains(search.Trim(), StringComparison.Ordinal))
                return;
            if (!AppearanceMapper.TryDerive(world, entity, out var descriptor))
                return;
            rows.Add(Genelife.Api.Appearance.AppearanceReadModel.Build(world, entity));
        });

        rows.Sort((a, b) =>
        {
            var byName = string.Compare(a.Name, b.Name, StringComparison.OrdinalIgnoreCase);
            return byName != 0 ? byName : a.NetworkId.CompareTo(b.NetworkId);
        });

        return new AppearancePage(rows.Skip(skip).Take(take).ToList(), rows.Count);
    }

    public AppearanceGenosStatus? BuildAppearance(ulong genosNetworkId)
    {
        if (world is null || !networkIds.TryGetEntity(new NetworkId(genosNetworkId), out var entity))
            return null;
        if (!AppearanceMapper.TryDerive(world, entity, out _))
            return null;
        return Genelife.Api.Appearance.AppearanceReadModel.Build(world, entity);
    }

    /// <summary>
    /// The structured cause payload for one genos: facts only, phrased by the client
    /// (GDD ch.08 §8.5(2)). Returns null when the genos does not exist.
    /// </summary>
    public GenosCausesStatus? BuildCauses(ulong genosNetworkId)
    {
        if (world is null || !networkIds.TryGetEntity(new NetworkId(genosNetworkId), out var entity))
            return null;
        if (!world.IsAlive(entity))
            return null;

        var name = world.TryGet<GenName>(entity, out var genName) ? genName.Name : string.Empty;
        return new GenosCausesStatus(
            genosNetworkId,
            name,
            tick,
            CauseReadModel.Build(world, entity, tick, economy?.Ledger));
    }

    /// <summary>
    /// The caller's OWN payslip window (GLF-66): the last <paramref name="take"/> pay cycles for one
    /// genos, newest first, read from the archive the tick drain builds out of <c>WagesPaid</c>.
    ///
    /// <para>Like <see cref="BuildCauses"/> it takes a genos id and makes no ownership claim; the
    /// endpoint resolves that id from the authenticated session, never from the request. Empty means
    /// this life has no pay cycles yet — not that the document is missing.</para>
    /// </summary>
    public PlayerPayslipsStatus? BuildPayslips(ulong genosNetworkId, int take)
    {
        if (economy is null || genosNetworkId == 0)
            return null;

        var ticksPerDay = Math.Max(1, economy.Clock.TicksPerDay);
        var recent = economy.Payslips.Recent(genosNetworkId, take);
        var payslips = new List<PayslipStatus>(recent.Count);
        foreach (var line in recent)
        {
            payslips.Add(new PayslipStatus(
                line.CompanyId,
                line.Tick / ticksPerDay,
                line.GrossCents,
                line.TaxCents,
                line.EmployeePensionCents,
                line.EmployerPensionCents,
                line.NetCents,
                line.UnpaidGrossCents,
                line.UnpaidNetCents,
                line.Tick));
        }

        return new PlayerPayslipsStatus(genosNetworkId, payslips);
    }

    /// <summary>The household's members head-first by network id — facts only, no NPCs, no counts.</summary>
    public IReadOnlyList<InteriorOccupantDto> HouseholdOccupants(Entity householdEntity)
    {
        var result = new List<InteriorOccupantDto>();
        if (world is null || economy is null || !world.IsAlive(householdEntity) || !world.Has<Household>(householdEntity))
            return result;

        var head = world.Get<Household>(householdEntity).Head;
        var members = economy.Housing.GetMembers(householdEntity)
            .Where(member => world.IsAlive(member))
            .OrderBy(member => member == head ? 0 : 1)
            .ThenBy(member => GetNetworkId(world, member))
            .ToList();

        foreach (var member in members)
        {
            var name = world.TryGet<GenName>(member, out var genName) ? genName.Name : string.Empty;
            var role = world.Has<HouseholdMember>(member)
                ? world.Get<HouseholdMember>(member).Role.ToString()
                : HouseholdRole.Other.ToString();
            result.Add(new InteriorOccupantDto(GetNetworkId(world, member), name, role));
        }

        return result;
    }

    public PlayerHouseholdStatus? BuildPlayerHousehold(ulong genosNetworkId)
    {
        if (world is null || economy is null ||
            !networkIds.TryGetEntity(new NetworkId(genosNetworkId), out var genos) ||
            !world.IsAlive(genos) || !world.Has<HouseholdMember>(genos))
            return null;

        var householdEntity = world.Get<HouseholdMember>(genos).Household;
        if (!world.IsAlive(householdEntity) || !world.Has<Household>(householdEntity))
            return null;

        var household = world.Get<Household>(householdEntity);
        var members = new List<PlayerHouseholdMemberStatus>();
        foreach (var member in economy.Housing.GetMembers(householdEntity))
        {
            if (!world.IsAlive(member))
                continue;

            var name = world.TryGet<GenName>(member, out var genName) ? genName.Name : string.Empty;
            var role = world.Has<HouseholdMember>(member)
                ? world.Get<HouseholdMember>(member).Role.ToString()
                : HouseholdRole.Other.ToString();
            var causes = CauseReadModel.Build(world, member, tick, economy.Ledger);

            members.Add(new PlayerHouseholdMemberStatus(
                GetNetworkId(world, member),
                name,
                role,
                causes));
        }

        members.Sort((a, b) => a.GenosNetworkId.CompareTo(b.GenosNetworkId));

        ulong? unitNetworkId = null;
        ulong? propertyNetworkId = null;
        if (household.Unit != Entity.Null && world.IsAlive(household.Unit) && world.Has<HousingUnit>(household.Unit))
        {
            unitNetworkId = GetNetworkId(world, household.Unit);
            var property = world.Get<HousingUnit>(household.Unit).Property;
            if (property != Entity.Null && world.IsAlive(property))
                propertyNetworkId = GetNetworkId(world, property);
        }

        return new PlayerHouseholdStatus(
            GetNetworkId(world, householdEntity),
            unitNetworkId,
            propertyNetworkId,
            tick,
            members);
    }

    public AppearanceFamilyStatus? BuildAppearanceFamily(ulong genosNetworkId)
    {
        if (world is null || !networkIds.TryGetEntity(new NetworkId(genosNetworkId), out var focal))
            return null;
        if (!AppearanceMapper.TryDerive(world, focal, out var focalDescriptor))
            return null;

        var members = new List<AppearanceFamilyMemberStatus>();
        var related = new HashSet<Entity>();
        var parents = relationshipIndex.ParentsOf(focal);
        var children = relationshipIndex.ChildrenOf(focal);

        foreach (var parent in parents)
            AddMember(members, related, parent, "parent", focalDescriptor);
        foreach (var child in children)
            AddMember(members, related, child, "child", focalDescriptor);

        var siblings = new HashSet<Entity>();
        foreach (var parent in parents)
            foreach (var sibling in relationshipIndex.ChildrenOf(parent))
                if (sibling != focal)
                    siblings.Add(sibling);
        foreach (var sibling in siblings)
            AddMember(members, related, sibling, "sibling", focalDescriptor);

        return new AppearanceFamilyStatus(
            Genelife.Api.Appearance.AppearanceReadModel.Build(world, focal),
            members);
    }

    public void AddMember(
        List<AppearanceFamilyMemberStatus> members,
        HashSet<Entity> seen,
        Entity entity,
        string relation,
        AppearanceDescriptor focal)
    {
        if (entity == Entity.Null || !world!.IsAlive(entity) || world.Has<Dead>(entity) ||
            !seen.Add(entity) || !AppearanceMapper.TryDerive(world, entity, out var descriptor))
            return;

        var resemblance = FamilyResemblance.Compare(focal, descriptor);
        members.Add(new AppearanceFamilyMemberStatus(
            relation,
            Genelife.Api.Appearance.AppearanceReadModel.Build(world, entity),
            resemblance.SharesSkinTone,
            resemblance.SharesFaceShape,
            resemblance.SharesHairColor,
            resemblance.SharesEyeColor,
            resemblance.SharedFields,
            resemblance.Score));
    }

    public AppearanceGenosStatus? BuildOwnAppearance(string playerId)
    {
        if (world is null || string.IsNullOrWhiteSpace(playerId) ||
            !playerRegistry.TryGet(playerId, out var profile) ||
            profile.ControlledGenos == Entity.Null || !world.IsAlive(profile.ControlledGenos))
            return null;
        if (!AppearanceMapper.TryDerive(world, profile.ControlledGenos, out _))
            return null;
        return Genelife.Api.Appearance.AppearanceReadModel.Build(world, profile.ControlledGenos);
    }

    public PlayerOverviewStatus BuildPlayerOverview()
    {
        if (world is null || economy is null)
            return new PlayerOverviewStatus(0, 0, 0, 0, 0, 0, 0, 0, 0);

        var active = 0;
        var awaiting = 0;
        var employed = 0;
        var housed = 0;

        foreach (var profile in playerRegistry.All())
        {
            if (profile.AwaitingContinuation)
            {
                awaiting++;
                continue;
            }

            var genos = profile.ControlledGenos;
            if (genos == Entity.Null || !world.IsAlive(genos) || world.Has<Dead>(genos))
                continue;

            active++;
            if (world.Has<Employee>(genos))
                employed++;
            if (world.Has<PlayerHousing>(genos) && world.Get<PlayerHousing>(genos).LeaseActive)
                housed++;
        }

        return new PlayerOverviewStatus(
            playerRegistry.Players.Count,
            active,
            awaiting,
            employed,
            housed,
            CountPendingPlayerInvitations(),
            playerRegistry.DeathsThisYear,
            playerRegistry.ContinuationsThisYear,
            playerRegistry.CommandsAppliedThisYear);
    }

    public PlayerLifePage BuildPlayerLives(
        int take = 100,
        int skip = 0,
        string? search = null,
        string? state = null)
    {
        if (world is null || economy is null)
            return new PlayerLifePage(Array.Empty<PlayerLifeStatus>(), 0);

        take = Math.Clamp(take, 1, 500);
        skip = Math.Max(0, skip);

        // One snapshot for the whole page, and only if a row needs it: an admin reading 500 lives must
        // not read the job market 500 times, nor at all when every row is employed.
        var seats = new Lazy<SeatMarket>(() => SeatMarket.Snapshot(world));
        var rows = new List<PlayerLifeStatus>();
        foreach (var profile in playerRegistry.All().OrderBy(p => p.PlayerId, StringComparer.Ordinal))
        {
            var status = BuildPlayerLifeStatus(profile, () => seats.Value);
            if (!MatchesPlayerFilter(status, search, state))
                continue;
            rows.Add(status);
        }

        return new PlayerLifePage(rows.Skip(skip).Take(take).ToList(), rows.Count);
    }

    /// <summary>
    /// The action catalogue read model (GDD chapter 08 §8.5(1)): one <c>Evaluate</c> per kind, the
    /// same evaluation the tick uses. Null when the world or the player is not ready.
    /// </summary>
    public ActionCatalogue? BuildActionCatalogue(string playerId, ActionCatalogueRequest request)
    {
        if (world is null || playerActions is null || string.IsNullOrWhiteSpace(playerId))
            return null;
        return playerActions.BuildCatalogue(playerId, request, tick);
    }

    public ActionCatalogue? BuildPlayerActionCatalogue(string playerId) =>
        BuildActionCatalogue(playerId, new ActionCatalogueRequest(0));

    public PlayerLifeStatus? BuildPlayerLife(string playerId)
    {
        if (world is null || economy is null || string.IsNullOrWhiteSpace(playerId))
            return null;
        if (!playerRegistry.TryGet(playerId, out var profile))
            return null;
        // GLF-79: the market is built on the branch that publishes it, not for every poll. SeatSearch
        // is null for an employed life, a too-young one and one with no tile — and /api/player/me is
        // the client's polled endpoint, so an eager snapshot charged every poll three world passes
        // (postings, employees, reserved seats) for a field it then dropped.
        var seats = new Lazy<SeatMarket>(() => SeatMarket.Snapshot(world));
        return BuildPlayerLifeStatus(profile, () => seats.Value);
    }

    public IReadOnlyList<PlayerInvitationStatus> BuildPlayerInvitations(string playerId)
    {
        if (world is null || string.IsNullOrWhiteSpace(playerId) ||
            !playerRegistry.TryGet(playerId, out var profile) ||
            profile.ControlledGenos == Entity.Null ||
            !world.IsAlive(profile.ControlledGenos))
            return Array.Empty<PlayerInvitationStatus>();

        return PendingInvitations(profile.ControlledGenos).ToList();
    }

    public Money WagePerDay(Money salaryPerCycle) =>
        salaryPerCycle.Multiply(1m / Math.Max(1, economy!.Clock.DaysPerMonth));

    public PlayerLifeStatus BuildPlayerLifeStatus(PlayerProfile profile, Func<SeatMarket> seats)
    {
        var worldRef = world!;
        var genos = profile.ControlledGenos;
        var genosAlive = genos != Entity.Null && worldRef.IsAlive(genos);
        var genosNetworkId = genosAlive && worldRef.Has<NetworkId>(genos)
            ? worldRef.Get<NetworkId>(genos).Value
            : profile.LastGenosNetworkId;

        var name = genosAlive && worldRef.Has<GenName>(genos) ? worldRef.Get<GenName>(genos).Name : null;
        var alive = genosAlive && worldRef.Has<Alive>(genos) ? worldRef.Get<Alive>(genos) : new Alive(0);
        var health = genosAlive && worldRef.Has<Health>(genos) ? worldRef.Get<Health>(genos).Value : 0f;
        var needs = genosAlive && worldRef.Has<Needs>(genos) ? worldRef.Get<Needs>(genos) : new Needs();
        var wallet = genosAlive && worldRef.Has<Wallet>(genos) ? worldRef.Get<Wallet>(genos).Balance.Cents : 0;
        var savings = genosAlive && worldRef.Has<SavingsAccount>(genos)
            ? worldRef.Get<SavingsAccount>(genos).Balance.Cents
            : 0;

        // Why an unemployed adult has no seat (GLF-73): the dial's not_employed refusal is a refusal
        // without a reason, and a player who is simply not granted a job is told nothing at all. The
        // numbers are published only where they can be measured (a walk needs a tile), only for an
        // adult (a child cannot hold a seat, so "no seat" would be a false cause), and never for an
        // employed life (the field is absent, not "hired").
        var seatSearch = !genosAlive || worldRef.Has<Employee>(genos) || !worldRef.Has<Alive>(genos) ||
                         worldRef.Get<Alive>(genos).Age < economy!.Life.Policy.WorkStartAge
            ? null
            : seats().Describe(
                worldRef.Has<TilePosition>(genos) ? (TileCoord?)worldRef.Get<TilePosition>(genos).Tile : null,
                PlayerOnboarding.WalkBudgetTiles);

        var employment = new PlayerEmploymentStatus(
            false, 0, 0, string.Empty, string.Empty, 0, 0, false, 0, 0, seatSearch);
        if (genosAlive && worldRef.Has<Employee>(genos))
        {
            var employee = worldRef.Get<Employee>(genos);
            var record = worldRef.Has<EmploymentRecord>(genos) ? worldRef.Get<EmploymentRecord>(genos) : default;
            var playerEmployment = worldRef.Has<PlayerEmployment>(genos)
                ? worldRef.Get<PlayerEmployment>(genos)
                : default;
            employment = new PlayerEmploymentStatus(
                true,
                GetNetworkId(worldRef, employee.Company),
                GetNetworkId(worldRef, employee.Office),
                employee.Position,
                employee.Seniority.ToString(),
                employee.SalaryPerCycle.Cents,
                WagePerDay(employee.SalaryPerCycle).Cents,
                worldRef.Has<CurrentAction>(genos) && worldRef.Get<CurrentAction>(genos).Type == ActionType.Working,
                playerEmployment.ConsecutiveMissedShifts,
                playerEmployment.LastAttendedTick);
        }

        var housing = new PlayerHousingStatus(false, 0, 0, 0, null, null, null, 0, 0, 0, false, 0, 0);
        if (genosAlive && worldRef.Has<PlayerHousing>(genos))
        {
            var lease = worldRef.Get<PlayerHousing>(genos);
            var household = lease.Household;
            var unit = lease.Unit;
            if (household != Entity.Null && worldRef.IsAlive(household) && worldRef.Has<Household>(household))
            {
                var householdData = worldRef.Get<Household>(household);
                if (unit != Entity.Null && worldRef.IsAlive(unit) && worldRef.Has<HousingUnit>(unit))
                {
                    var unitData = worldRef.Get<HousingUnit>(unit);
                    var property = unitData.Property;
                    var propertyName = property != Entity.Null && worldRef.IsAlive(property) &&
                                       worldRef.Has<Property>(property)
                        ? worldRef.Get<Property>(property).Name
                        : null;
                    var pantry = worldRef.Has<HouseholdPantry>(household)
                        ? worldRef.Get<HouseholdPantry>(household)
                        : default;
                    housing = new PlayerHousingStatus(
                        true,
                        GetNetworkId(worldRef, household),
                        GetNetworkId(worldRef, unit),
                        GetNetworkId(worldRef, property),
                        propertyName,
                        unitData.UnitNumber,
                        unitData.Tier.ToString(),
                        householdData.MonthlyRent.Cents,
                        householdData.RentArrears.Cents,
                        householdData.UtilityArrears.Cents,
                        lease.LeaseActive,
                        pantry.FoodUnits,
                        pantry.HouseholdGoods);
                }
                else
                {
                    housing = housing with
                    {
                        HouseholdId = GetNetworkId(worldRef, household),
                        RentCents = householdData.MonthlyRent.Cents,
                        RentArrearsCents = householdData.RentArrears.Cents,
                        UtilityArrearsCents = householdData.UtilityArrears.Cents
                    };
                }
            }
        }

        PlayerJobOfferStatus? jobOffer = null;
        if (genosAlive && worldRef.Has<PlayerJobOffer>(genos))
        {
            var offer = worldRef.Get<PlayerJobOffer>(genos);
            jobOffer = new PlayerJobOfferStatus(
                offer.OfferId,
                GetNetworkId(worldRef, offer.Posting),
                offer.Position,
                offer.SalaryPerCycle.Cents,
                offer.ExpiresTick);
        }

        PlayerLeaseOfferStatus? leaseOffer = null;
        if (genosAlive && worldRef.Has<PlayerLeaseOffer>(genos))
        {
            var offer = worldRef.Get<PlayerLeaseOffer>(genos);
            leaseOffer = new PlayerLeaseOfferStatus(
                offer.OfferId,
                GetNetworkId(worldRef, offer.Unit),
                GetNetworkId(worldRef, offer.Property),
                offer.MonthlyRent.Cents,
                offer.ExpiresTick);
        }

        ulong? partnerGenosId = null;
        string? partnerName = null;
        var children = 0;
        if (genosAlive)
        {
            var partner = relationshipIndex.PartnersOf(genos)
                .FirstOrNull(candidate => worldRef.IsAlive(candidate) && !worldRef.Has<Dead>(candidate));
            if (partner != Entity.Null && worldRef.IsAlive(partner))
            {
                partnerGenosId = GetNetworkId(worldRef, partner);
                partnerName = worldRef.Has<GenName>(partner) ? worldRef.Get<GenName>(partner).Name : null;
            }
            children = relationshipIndex.ChildrenOf(genos)
                .Count(child => worldRef.IsAlive(child) && !worldRef.Has<Dead>(child));
        }

        var invitations = genosAlive
            ? PendingInvitations(genos).ToList()
            : new List<PlayerInvitationStatus>();

        var audit = GetPlayerCommandAudit(profile.PlayerId, 10)
            .Select(result => new PlayerActionAuditStatus(
                result.CommandId,
                result.Kind.ToString(),
                result.Status.ToString(),
                result.Code,
                result.AppliedTick))
            .ToList();

        return new PlayerLifeStatus(
            profile.PlayerId,
            genosNetworkId,
            name,
            alive.Age,
            health,
            needs.Hunger,
            needs.Energy,
            needs.Hygiene,
            needs.Bladder,
            wallet,
            savings,
            genosAlive && !worldRef.Has<Dead>(genos),
            profile.AwaitingContinuation,
            profile.ContinuationPolicy.ToString(),
            profile.Observer,
            genosAlive && worldRef.Has<NutritionState>(genos) ? worldRef.Get<NutritionState>(genos).Balance : 0,
            genosAlive && worldRef.Has<NutritionState>(genos) ? worldRef.Get<NutritionState>(genos).ConsecutivePoorDays : 0,
            partnerGenosId,
            partnerName,
            children,
            employment,
            housing,
            jobOffer,
            leaseOffer,
            invitations,
            audit);
    }

    public IEnumerable<PlayerInvitationStatus> PendingInvitations(Entity genos)
    {
        var rows = new List<PlayerInvitationStatus>();
        world!.Query(in new QueryDescription().WithAll<FamilyInvitation>(),
            (ref FamilyInvitation invitation) =>
            {
                if (invitation.Status != FamilyInvitationStatus.Pending)
                    return;
                if (invitation.From != genos && invitation.To != genos)
                    return;
                rows.Add(new PlayerInvitationStatus(
                    invitation.Id,
                    GetNetworkId(world!, invitation.From),
                    GetNetworkId(world!, invitation.To),
                    invitation.Kind.ToString(),
                    invitation.Status.ToString(),
                    invitation.ExpiresTick,
                    invitation.CreatedTick));
            });
        return rows
            .OrderByDescending(row => row.CreatedTick)
            .ThenBy(row => row.Id);
    }

    public int CountPendingPlayerInvitations()
    {
        var players = new HashSet<Entity>();
        foreach (var profile in playerRegistry.All())
            if (profile.ControlledGenos != Entity.Null && world!.IsAlive(profile.ControlledGenos))
                players.Add(profile.ControlledGenos);

        var count = 0;
        world!.Query(in new QueryDescription().WithAll<FamilyInvitation>(),
            (ref FamilyInvitation invitation) =>
            {
                if (invitation.Status == FamilyInvitationStatus.Pending &&
                    (players.Contains(invitation.From) || players.Contains(invitation.To)))
                    count++;
            });
        return count;
    }

    private static bool MatchesPlayerFilter(PlayerLifeStatus status, string? search, string? state)
    {
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            var matches = status.PlayerId.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                          (status.Name?.Contains(term, StringComparison.OrdinalIgnoreCase) ?? false);
            if (!matches)
                return false;
        }

        if (!string.IsNullOrWhiteSpace(state))
        {
            return state.Trim().ToLowerInvariant() switch
            {
                "active" => status.IsAlive && !status.AwaitingContinuation,
                "awaiting" => status.AwaitingContinuation,
                "employed" => status.Employment.Employed,
                "unemployed" => status.IsAlive && !status.Employment.Employed,
                "housed" => status.Housing.Housed,
                "homeless" => status.IsAlive && !status.Housing.Housed,
                _ => true
            };
        }

        return true;
    }
}
