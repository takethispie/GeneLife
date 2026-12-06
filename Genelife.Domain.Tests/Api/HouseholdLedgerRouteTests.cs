using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using Arch.Core;
using Genelife.Api.Auth;
using Genelife.Api.DTOs;
using Genelife.Api.Endpoints.Wolverine;
using Genelife.Api.Services;
using Genelife.Components.Consumption;
using Genelife.Components.Employment;
using Genelife.Components.Family;
using Genelife.Components.Finance;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Player;
using Genelife.Enums;
using Genelife.Family;
using Genelife.Values;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Mvc;

namespace Genelife.UnitTests.Api;

/// <summary>
/// Item 67, tested at the ROUTE: <c>GET /api/household/ledger</c> answers with the CALLER's own household
/// as the M03 screen reads it — header, members, the month's money, the dwelling, the pantry, the lineage
/// record and the continuity rule — and every absence is absent rather than a plausible zero.
///
/// <para>
/// <b>Why the route and not the helper.</b> GLF-72's lesson: a helper-level test proves a copy, only the
/// route proves the payload. These tests call <see cref="HouseholdLedgerEndpoints.Ledger"/> with a
/// <c>Player</c> principal and serialise what it returns with the API's own JSON conventions, so the two
/// things the route could get wrong — resolving the life from the SESSION, and answering a household that
/// does not exist with a 404 rather than an empty one — are exercised here and not in a second
/// implementation.
/// </para>
///
/// <para>
/// <b>The money test is the arithmetic.</b> The period's lines are read off the components, and
/// <c>NetCents</c> is asserted to be exactly their sum: a budget whose lines do not reconcile with its
/// total is the defect this read exists to avoid.
/// </para>
///
/// <para>
/// <b>The fixture seeds facts, then reads them back.</b> Everything is written through the engine's own
/// world and the housing registry (so the member list and the pooled cash are the registry's, not a
/// parallel list), and every expected figure is either the seeded value or one documented arithmetic step
/// over it. Nothing asserts a number the payload could only know by inventing it.
/// </para>
/// </summary>
public sealed class HouseholdLedgerRouteTests
{
    private const string PlayerId = "item67-player";
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_ledger_route_is_player_policy_only()
    {
        var method = typeof(HouseholdLedgerEndpoints).GetMethod(nameof(HouseholdLedgerEndpoints.Ledger));

        Assert.NotNull(method);
        Assert.Null(method!.GetCustomAttribute<AllowAnonymousAttribute>());

        // Without a policy the API-wide fallback is RequireAuthenticatedUser, which any token satisfies —
        // exactly how the operator ledger read stayed open. The policy must be ON the route.
        var policies = method.GetCustomAttributes<AuthorizeAttribute>(inherit: false).ToList();
        var authorize = Assert.Single(policies);
        Assert.Equal(AuthPolicies.Player, authorize.Policy);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_route_takes_no_genos_id_so_a_caller_cannot_ask_for_another_life()
    {
        var method = typeof(HouseholdLedgerEndpoints).GetMethod(nameof(HouseholdLedgerEndpoints.Ledger));
        Assert.NotNull(method);

        // SESSION-SCOPED BY CONSTRUCTION, the same rule as /api/payslips/me: the only inputs are the
        // engine and the request's principal. There is no parameter an id could travel in, so a bound
        // query string cannot redirect the read at another life.
        var parameters = method!.GetParameters();
        Assert.Equal(2, parameters.Length);
        Assert.Equal(typeof(SimulationEngine), parameters[0].ParameterType);
        Assert.Equal(typeof(HttpContext), parameters[1].ParameterType);
        Assert.DoesNotContain(parameters, parameter => parameter.GetCustomAttributes()
            .Any(attribute => attribute is FromQueryAttribute or FromRouteAttribute));

        using var world = new Fixture();
        var facts = world.SeedFacts();

        // A caller naming the parent's genos — a real other life, in another household — still reads
        // their OWN household: the request cannot name a life.
        var context = Caller(PlayerId, $"?genosNetworkId={facts.ParentNetworkId}&genos={facts.ParentNetworkId}");
        var payload = Payload(HouseholdLedgerEndpoints.Ledger(world.Engine, context));

        Assert.Equal(world.HouseholdId, payload.HouseholdNetworkId);
        Assert.All(payload.Members, member => Assert.Equal(
            world.HouseholdEntity, world.HouseholdOf(member.GenosNetworkId)));
        Assert.DoesNotContain(payload.Members, member => member.GenosNetworkId == facts.ParentNetworkId);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_player_reads_their_household_on_the_wire_with_the_facts_the_screen_composes_from()
    {
        using var world = new Fixture();
        var facts = world.SeedFacts();

        var payload = Payload(HouseholdLedgerEndpoints.Ledger(world.Engine, Caller(PlayerId)));
        var json = JsonSerializer.Serialize(payload, WireJson);

        // The read states its own freshness and the calendar it is in, so the client converts ticks
        // with the server's day length instead of a second copy.
        Assert.Equal(world.HouseholdId, payload.HouseholdNetworkId);
        Assert.Equal(payload.AsOfTick, world.Engine.GetWorldData().Tick);
        Assert.Equal(world.Clock.TicksPerDay, payload.TicksPerDay);

        // The header: the household the caller lives in, its dwelling, its pooled cash and its counts.
        Assert.Equal(world.HouseholdId, payload.Header.HouseholdNetworkId);
        Assert.Equal("Renter", payload.Header.Tenure);
        Assert.Equal(91_001UL, payload.Header.PropertyNetworkId);
        Assert.Equal("Kestrel Row", payload.Header.PropertyName);
        Assert.Equal("Millbank", payload.Header.District);
        Assert.Equal("24", payload.Header.UnitNumber);
        Assert.Equal("Basic", payload.Header.Tier);
        Assert.Equal(124_200, payload.Header.SharedCashCents);

        // No savings account was seeded, so the pooled savings are the registry's own zero — a held
        // "nothing" rather than an absent fact.
        Assert.Equal(0, payload.Header.SharedSavingsCents);

        Assert.Equal(9_600, payload.Header.RentPerMonthCents);
        Assert.Equal(320, payload.Header.RentPerDayCents);
        Assert.Equal(facts.TenancyStartTick, payload.Header.TenancyStartTick);

        // The documented day arithmetic, not a magic number: whole in-game days since the move-in.
        Assert.Equal(
            (int)((payload.AsOfTick - facts.TenancyStartTick) / payload.TicksPerDay),
            payload.Header.TenancyAgeDays);

        Assert.Equal(3, payload.Header.MemberCount);
        Assert.Equal(1, payload.Header.WardCount);
        Assert.Equal(2, payload.Header.EarnerCount);
        Assert.Equal(0, payload.Header.RentArrearsCents);
        Assert.Equal(0, payload.Header.UtilityArrearsCents);
        Assert.False(payload.Header.NoUtilities);

        // The members: head first, with the seat and the wage the payroll posts from.
        Assert.Equal(3, payload.Members.Count);
        var head = payload.Members[0];
        Assert.Equal(world.PlayerNetworkId, head.GenosNetworkId);
        Assert.Equal("Mira Voss", head.Name);
        Assert.Equal("Head", head.Role);
        Assert.Equal("packer", head.JobTitle);
        Assert.Equal(1_000, head.WagePerDayCents);
        Assert.Equal(90_000, head.WagePerCycleCents);
        Assert.NotNull(head.HealthValue);

        // The next thing the simulation will do, in the schedule vocabulary: nothing is in flight in a
        // world that has not ticked, so the clock's own commitments are stated.
        Assert.Equal("payday", head.NextEventCode);
        Assert.Equal(world.Clock.NextPayCycleBoundary(payload.AsOfTick), head.NextEventTick);

        var partner = payload.Members.Single(member => member.Role == "Partner");
        Assert.Equal("warehouse clerk", partner.JobTitle);
        Assert.Equal(1_000, partner.WagePerDayCents);

        var child = payload.Members.Single(member => member.Role == "Child");
        Assert.Equal(7, child.Age);
        Assert.Null(child.JobTitle);
        Assert.Equal("rent_due", child.NextEventCode);
        Assert.Equal(world.Clock.NextMonthBoundary(payload.AsOfTick), child.NextEventTick);

        // The dwelling and the pantry: the model's own numbers, not a mockup's.
        Assert.Equal(world.UnitNetworkId, payload.House.UnitNetworkId);
        Assert.Equal(91_001UL, payload.House.PropertyNetworkId);
        Assert.Equal(3, payload.House.Capacity);
        Assert.Equal(3, payload.House.OccupantCount);
        Assert.False(payload.House.Overcrowded);
        Assert.False(payload.House.IsCondemned);
        Assert.Equal(0.55f, payload.House.Condition);
        Assert.True(payload.House.Metered);
        Assert.Equal("Full", payload.House.WaterService);
        Assert.Equal("Full", payload.House.ElectricityService);

        Assert.True(payload.Pantry.HasPantry);
        Assert.Equal(14, payload.Pantry.FoodUnits);
        Assert.Equal(3, payload.Pantry.HouseholdGoods);

        // Every section is on the wire under the name the client will read it by, and no field carries
        // a currency glyph or a preformatted word.
        Assert.Contains("\"householdNetworkId\":", json, StringComparison.Ordinal);
        Assert.Contains("\"sharedCashCents\":124200", json, StringComparison.Ordinal);
        Assert.Contains("\"rentPerDayCents\":320", json, StringComparison.Ordinal);
        Assert.Contains("\"wagePerDayCents\":1000", json, StringComparison.Ordinal);
        Assert.Contains("\"utilitiesWaterCents\":700", json, StringComparison.Ordinal);
        Assert.Contains("\"foodUnits\":14", json, StringComparison.Ordinal);
        Assert.Contains("\"nextEventCode\":\"payday\"", json, StringComparison.Ordinal);
        Assert.Contains($"\"generationCount\":{payload.Lineage.GenerationCount}", json, StringComparison.Ordinal);
        Assert.Contains($"\"knownCount\":{payload.Lineage.KnownCount}", json, StringComparison.Ordinal);
        Assert.Contains("\"trustReleaseAgeYears\":18", json, StringComparison.Ordinal);
        Assert.DoesNotContain("₡", json, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_member_with_no_seat_states_no_wage_and_never_a_zero()
    {
        using var world = new Fixture();
        world.SeedFacts();

        var payload = Payload(HouseholdLedgerEndpoints.Ledger(world.Engine, Caller(PlayerId)));
        var json = JsonSerializer.Serialize(payload, WireJson);

        var child = payload.Members.Single(member => member.Role == "Child");
        Assert.Null(child.JobTitle);
        Assert.Null(child.WagePerDayCents);
        Assert.Null(child.WagePerCycleCents);

        // AC-4b on the wire: the absence is null, never a plausible 0.00 / 0 %.
        Assert.DoesNotContain("\"wagePerDayCents\":0", json, StringComparison.Ordinal);
        Assert.Contains("\"wagePerDayCents\":null", json, StringComparison.Ordinal);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_household_with_no_pantry_and_an_empty_one_are_different_states()
    {
        using var world = new Fixture();
        world.SeedFacts();

        // Empty, not absent: the household HAS a pantry and it holds nothing.
        world.Engine.ExecuteWithWorld(currentWorld =>
        {
            var pantry = currentWorld.Get<HouseholdPantry>(world.HouseholdEntity);
            pantry.FoodUnits = 0;
            pantry.HouseholdGoods = 0;
            currentWorld.Get<HouseholdPantry>(world.HouseholdEntity) = pantry;
            return true;
        });

        var empty = Payload(HouseholdLedgerEndpoints.Ledger(world.Engine, Caller(PlayerId)));
        Assert.True(empty.Pantry.HasPantry);
        Assert.Equal(0, empty.Pantry.FoodUnits);

        // ...and a household that carries no pantry at all says so, rather than claiming an empty one.
        world.Engine.ExecuteWithWorld(currentWorld =>
        {
            currentWorld.Remove<HouseholdPantry>(world.HouseholdEntity);
            return true;
        });

        var absent = Payload(HouseholdLedgerEndpoints.Ledger(world.Engine, Caller(PlayerId)));
        Assert.False(absent.Pantry.HasPantry);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_period_lines_reconcile_with_the_period_total()
    {
        using var world = new Fixture();
        world.SeedFacts();

        var payload = Payload(HouseholdLedgerEndpoints.Ledger(world.Engine, Caller(PlayerId)));
        var period = payload.Period;

        // Two earners on 900.00 a cycle, three months to the cycle: 2 x 30_000 a month.
        Assert.Equal("month", period.PeriodKind);
        Assert.Equal((int)(payload.AsOfTick / (long)world.Clock.TicksPerMonth) + 1, period.PeriodNumber);
        Assert.Equal(world.Clock.DaysPerMonth, period.DaysPerMonth);
        Assert.Equal(2, period.EarnerCount);
        Assert.Equal(60_000, period.WagesInCents);
        Assert.Equal(9_600, period.RentCents);
        Assert.Equal(payload.Header.RentPerMonthCents, period.RentCents);

        // The bill is the meter's own tariff, split: water 5.00 + 2 units x 1.00, power 6.00 + 7 x 1.50.
        Assert.Equal(700, period.UtilitiesWaterCents);
        Assert.Equal(1_650, period.UtilitiesPowerCents);
        Assert.Equal(0, period.UtilitiesSubsidyCents);
        Assert.Equal(2_350, period.UtilitiesDueCents);
        Assert.Equal(12_000, period.ConsumptionCents);
        Assert.Equal(0, period.ConsumptionUnmetCents);

        // THE ARITHMETIC: the total is the lines and nothing else.
        Assert.Equal(
            period.WagesInCents - period.RentCents - period.UtilitiesDueCents - period.ConsumptionCents,
            period.NetCents);
        Assert.Equal(36_050, period.NetCents);

        // The period's own commitments are the clock's boundaries, not predictions.
        Assert.Equal(world.Clock.NextPayCycleBoundary(payload.AsOfTick), period.NextPaydayTick);
        Assert.Equal(world.Clock.NextMonthBoundary(payload.AsOfTick), period.NextRentDueTick);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_household_with_no_meter_has_no_water_power_split()
    {
        using var world = new Fixture();
        world.SeedFacts();

        world.Engine.ExecuteWithWorld(currentWorld =>
        {
            currentWorld.Remove<HouseholdMeter>(world.HouseholdEntity);
            return true;
        });

        var payload = Payload(HouseholdLedgerEndpoints.Ledger(world.Engine, Caller(PlayerId)));

        // A tier estimate is a single figure: it has no water/power split, so none is invented.
        Assert.False(payload.House.Metered);
        Assert.Null(payload.House.WaterService);
        Assert.Null(payload.House.ElectricityService);
        Assert.Null(payload.Period.UtilitiesWaterCents);
        Assert.Null(payload.Period.UtilitiesPowerCents);

        // The bill is still the tier estimate the rent pass would post, net of the subsidy...
        Assert.Equal(
            Genelife.Housing.HousingCostPolicy.UtilityBill(
                HousingTier.Basic, 3, 3, world.Clock.MonthOfYear(payload.AsOfTick), 0.55f).Cents,
            payload.Period.UtilitiesDueCents);

        // ...and the arithmetic still reconciles, over the figures that ARE held.
        Assert.Equal(
            payload.Period.WagesInCents - payload.Period.RentCents - payload.Period.UtilitiesDueCents -
            payload.Period.ConsumptionCents,
            payload.Period.NetCents);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_lineage_publishes_the_records_counts_and_never_draws_fewer_than_it_names()
    {
        using var world = new Fixture();
        var facts = world.SeedFacts();

        var payload = Payload(HouseholdLedgerEndpoints.Ledger(world.Engine, Caller(PlayerId)));
        var lineage = payload.Lineage;

        // The counts are the RECORD's (owner ruling, item 38 §2): the node list is what the walk found,
        // and the two counts are read off that same record — never off the drawn tree.
        Assert.Equal(lineage.Nodes.Count, lineage.KnownCount);
        Assert.Equal(
            lineage.Nodes.Where(node => node.Generation.HasValue)
                .Select(node => node.Generation!.Value)
                .Distinct()
                .Count(),
            lineage.GenerationCount);
        Assert.Equal(lineage.Nodes.Select(node => node.GenosNetworkId).Distinct().Count(), lineage.Nodes.Count);

        var own = Assert.Single(lineage.Nodes, node => node.IsPlayer);
        Assert.Equal("self", own.Relation);
        Assert.Equal(0, own.Generation);
        Assert.Equal(world.PlayerNetworkId, own.GenosNetworkId);
        Assert.NotNull(own.BirthYear);
        Assert.Null(own.DeathTick);
        Assert.Null(own.DeathYear);
        Assert.Null(own.DeathCause);

        var parent = Assert.Single(lineage.Nodes, node => node.Relation == "parent");
        Assert.Equal(facts.ParentNetworkId, parent.GenosNetworkId);
        Assert.Equal(-1, parent.Generation);
        Assert.NotNull(parent.BirthYear);

        var partner = Assert.Single(lineage.Nodes, node => node.Relation == "partner");
        Assert.Equal(facts.PartnerNetworkId, partner.GenosNetworkId);
        Assert.Equal(0, partner.Generation);

        // The join line's facts: the pairing's own edge, and no invented widow/remarriage.
        var join = Assert.Single(own.Partnerships);
        Assert.Equal(facts.PartnerNetworkId, join.PartnerGenosId);
        Assert.Equal("Rafe Voss", join.PartnerName);
        Assert.NotNull(join.SinceYear);
        Assert.Null(join.EndedYear);
        Assert.Null(join.PartnerDiedYear);

        // The estate rule's FIELDS: the partner is the first allocation (the first tier), and the trust
        // age is the policy's own work-start age — never a sentence.
        Assert.Equal(facts.PartnerNetworkId, payload.Continuity.HeirGenosId);
        Assert.Equal(18, payload.Continuity.TrustReleaseAgeYears);
        Assert.NotEqual(payload.Continuity.HeirGenosId, payload.Continuity.AlternateGenosId);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_dead_ancestor_states_its_death_as_a_tick_a_year_and_a_cause_token()
    {
        using var world = new Fixture();
        var facts = world.SeedFacts();

        var diedAt = world.Engine.GetWorldData().Tick;
        world.Engine.ExecuteWithWorld(currentWorld =>
        {
            currentWorld.Add(world.ParentOf(facts.ParentNetworkId), new Dead(diedAt, DeathCause.Illness));
            return true;
        });

        var payload = Payload(HouseholdLedgerEndpoints.Ledger(world.Engine, Caller(PlayerId)));

        var parent = Assert.Single(payload.Lineage.Nodes, node => node.Relation == "parent");
        Assert.Equal(diedAt, parent.DeathTick);
        Assert.Equal(world.Clock.YearOf(diedAt), parent.DeathYear);
        Assert.Equal("Illness", parent.DeathCause);

        // A dead ancestor is still in the record and still counted — faded, never hidden.
        Assert.Contains(payload.Lineage.Nodes, node => node.GenosNetworkId == facts.ParentNetworkId);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_genos_that_belongs_to_no_household_is_a_404_not_an_empty_household()
    {
        using var world = new Fixture();
        world.SeedFacts();

        world.Engine.ExecuteWithWorld(currentWorld =>
        {
            currentWorld.Remove<HouseholdMember>(world.PlayerEntity);
            return true;
        });

        var result = HouseholdLedgerEndpoints.Ledger(world.Engine, Caller(PlayerId));

        // The screen's "no household" state, never a plausible empty household: the route answers 404 and
        // the engine's own build answers null for the same genos.
        var status = Assert.IsAssignableFrom<IStatusCodeHttpResult>(result);
        Assert.Equal(StatusCodes.Status404NotFound, status.StatusCode);
        Assert.Null(world.Engine.BuildHouseholdLedger(world.PlayerNetworkId));
    }

    private static HouseholdLedgerStatus Payload(IResult result) =>
        Assert.IsType<Ok<HouseholdLedgerStatus>>(result).Value!;

    /// <summary>A principal exactly as the API builds one: the role claim type is <c>role</c>.</summary>
    private static DefaultHttpContext Caller(string playerId, string? query = null)
    {
        var identity = new ClaimsIdentity(
            [new Claim(AuthClaimTypes.Role, AuthRoles.Player), new Claim(AuthClaimTypes.PlayerId, playerId)],
            authenticationType: "test",
            nameType: AuthClaimTypes.PlayerId,
            roleType: AuthClaimTypes.Role);
        var context = new DefaultHttpContext { User = new ClaimsPrincipal(identity) };
        if (query is not null)
            context.Request.QueryString = new QueryString(query);
        return context;
    }

    /// <summary>
    /// A live engine with a player life, then the facts the payload tests assert: two earners, a ward, a
    /// meter read, a stocked pantry and the lineage edges. Everything is written through the engine's own
    /// world AND its housing registry, exactly as the systems write it, so the read is tested against
    /// component state and not a parallel fixture.
    /// </summary>
    private sealed class Fixture : IDisposable
    {
        private const ulong PropertyNetworkId = 91_001;
        private const long MonthlyRentCents = 9_600;
        private const long SalaryPerCycleCents = 90_000;

        public Fixture()
        {
            Engine = new SimulationEngine();
            Engine.Initialize();
            Engine.GeneratePopulation(60);

            PlayerNetworkId = Engine.EnsurePlayerGenos(PlayerId);
            Assert.NotEqual(0UL, PlayerNetworkId);

            // Utilities are fully subsidised by default; this household's bill is not, so the read's
            // water/power arithmetic and the subsidy field are both asserted against a real figure.
            Engine.Economy!.UtilityOptions.SubsidyBasisPoints = 0;

            PlayerEntity = EntityOf(PlayerNetworkId);
            Assert.NotEqual(Entity.Null, PlayerEntity);

            HouseholdEntity = Engine.ExecuteWithWorld(world =>
                world.Get<HouseholdMember>(PlayerEntity).Household);
            Assert.NotEqual(Entity.Null, HouseholdEntity);

            (HouseholdId, UnitNetworkId) = Engine.ExecuteWithWorld(world => (
                SimulationEngineNetworkId(world, HouseholdEntity),
                SimulationEngineNetworkId(world, world.Get<Household>(HouseholdEntity).Unit)));
            Assert.NotEqual(0UL, HouseholdId);
            Assert.NotEqual(0UL, UnitNetworkId);
        }

        public SimulationEngine Engine { get; }
        public SimulationClock Clock => Engine.Clock;
        public ulong PlayerNetworkId { get; }
        public Entity PlayerEntity { get; }
        public Entity HouseholdEntity { get; }
        public ulong HouseholdId { get; }
        public ulong UnitNetworkId { get; }

        /// <summary>Writes the household, its members' seats, its meter, pantry, wallets and lineage edges.</summary>
        public FixtureFacts SeedFacts()
        {
            var economy = Engine.Economy!;
            var relationships = Engine.RelationshipService!;
            var asOfTick = Engine.GetWorldData().Tick;
            var day = Math.Max(1, Clock.TicksPerDay);

            // A tenancy the read can date: the move-in is six in-game days before now, or the first
            // positive tick of a world that has not ticked yet.
            var tenancyStart = Math.Max(1L, asOfTick - 6L * day);

            var candidates = Engine.ExecuteWithWorld(world =>
            {
                var found = new List<Entity>();
                world.Query(
                    new QueryDescription().WithAll<NetworkId, GenName, Alive>().WithNone<Dead>(),
                    (Entity entity, ref NetworkId networkId) =>
                    {
                        if (networkId.Value != PlayerNetworkId && found.Count < 8)
                            found.Add(entity);
                    });
                Assert.True(found.Count >= 3, $"The generated town holds {found.Count} spare genoses.");
                return found;
            });

            return Engine.ExecuteWithWorld(world =>
            {
                // The lineage first, so the members below are the ones the edges name: a parent above
                // the player and a pairing beside them. A generated genos can already carry edges of
                // their own (a seeded couple is normal), so this takes the first candidate the
                // relationship service accepts — its validation, not a second one here.
                var parent = Link(world, relationships, candidates, PlayerEntity, RelationshipKind.Parent, null);
                var partner = Link(world, relationships, candidates, PlayerEntity, RelationshipKind.Partner, parent);
                var ward = candidates.First(entity => entity != parent && entity != partner);

                // Who lives here: the partner and the ward, in the caller's own household.
                world.Get<GenName>(PlayerEntity) = new GenName("Mira Voss");

                MoveIn(world, economy, partner, HouseholdEntity, HouseholdRole.Partner, age: 34, name: "Rafe Voss");
                MoveIn(world, economy, ward, HouseholdEntity, HouseholdRole.Child, age: 7, name: "Fenn Voss");

                var unit = world.Get<Household>(HouseholdEntity).Unit;
                ref var household = ref world.Get<Household>(HouseholdEntity);
                household.Head = PlayerEntity;
                household.Tenure = Tenure.Renter;
                household.MonthlyRent = Money.FromCents(MonthlyRentCents);
                household.MoveInTick = tenancyStart;
                world.Get<Household>(HouseholdEntity) = household;

                var property = world.Create(
                    new Property("Kestrel Row", "Millbank", Entity.Null, 1),
                    new NetworkId(PropertyNetworkId));
                var unitData = world.Get<HousingUnit>(unit);
                unitData.Property = property;
                unitData.UnitNumber = "24";
                unitData.Tier = HousingTier.Basic;
                unitData.Capacity = 3;
                unitData.Condition = 0.55f;
                world.Get<HousingUnit>(unit) = unitData;

                world.Add(HouseholdEntity, new HouseholdMeter
                {
                    WaterUsage = 2,
                    ElectricityUsage = 7,
                    WaterLevel = ServiceLevel.Full,
                    ElectricityLevel = ServiceLevel.Full
                });

                // Money: the pooled wallets the rent pass draws from, with no savings to fall back on.
                SetWallet(world, PlayerEntity, 100_000);
                SetWallet(world, partner, 24_200);
                Remove<SavingsAccount>(world, PlayerEntity);
                Remove<SavingsAccount>(world, partner);

                // The month's consumer pass, for the household's adults only.
                SetConsumption(world, PlayerEntity, 12_000);
                SetConsumption(world, partner, 0);
                SetConsumption(world, ward, 0);

                // Seats: the wage each member is paid from. The ward has no seat on purpose — the
                // absence the screen renders as "no income".
                SetSeat(world, PlayerEntity, "packer", SalaryPerCycleCents);
                SetSeat(world, partner, "warehouse clerk", SalaryPerCycleCents);
                Remove<Employee>(world, ward);

                // The pantry: fourteen food units, as a stocked household holds them.
                if (!world.Has<HouseholdPantry>(HouseholdEntity))
                    world.Add(HouseholdEntity, new HouseholdPantry());
                var pantry = world.Get<HouseholdPantry>(HouseholdEntity);
                pantry.FoodUnits = 14;
                pantry.HouseholdGoods = 3;
                pantry.LastPurchaseTick = Math.Max(1L, asOfTick - day);
                world.Get<HouseholdPantry>(HouseholdEntity) = pantry;

                return new FixtureFacts(
                    tenancyStart,
                    SimulationEngineNetworkId(world, parent),
                    SimulationEngineNetworkId(world, partner),
                    SimulationEngineNetworkId(world, ward));
            });
        }


        /// <summary>The household a genos belongs to, as the registry and the component agree on it.</summary>
        public Entity HouseholdOf(ulong genosNetworkId) =>
            Engine.ExecuteWithWorld(world => EntityOfInWorld(world, genosNetworkId) is var entity &&
                entity != Entity.Null && world.Has<HouseholdMember>(entity)
                    ? world.Get<HouseholdMember>(entity).Household
                    : Entity.Null);

        public Entity ParentOf(ulong genosNetworkId) => EntityOf(genosNetworkId);

        private Entity EntityOf(ulong networkId) =>
            Engine.ExecuteWithWorld(world => EntityOfInWorld(world, networkId));

        private static Entity EntityOfInWorld(World world, ulong networkId)
        {
            var found = Entity.Null;
            if (networkId == 0)
                return found;

            world.Query(new QueryDescription().WithAll<NetworkId>(), (Entity entity, ref NetworkId id) =>
            {
                if (found == Entity.Null && id.Value == networkId)
                    found = entity;
            });
            return found;
        }

        private static ulong SimulationEngineNetworkId(World world, Entity entity) =>
            entity != Entity.Null && world.IsAlive(entity) && world.Has<NetworkId>(entity)
                ? world.Get<NetworkId>(entity).Value
                : 0UL;

        /// <summary>
        /// Makes the player's <paramref name="kind"/> edge with the first candidate the relationship
        /// service accepts. A refused attempt changes nothing, which is why trying candidates in order
        /// is safe: <c>Parent</c> can hit an ancestry cycle and <c>Partner</c> a genos already paired.
        /// </summary>
        private static Entity Link(
            World world,
            RelationshipService relationships,
            List<Entity> candidates,
            Entity player,
            RelationshipKind kind,
            Entity? excluded)
        {
            foreach (var candidate in candidates)
            {
                if (candidate == excluded)
                    continue;

                // A generated adult is normally in a seeded couple, and the service allows one partner
                // at a time: the pairing that exists is ended first, through the service's own call.
                if (kind == RelationshipKind.Partner && ExistingPartner(world, candidate) is { } existing &&
                    existing != Entity.Null && !relationships.EndPartnership(candidate, existing, 0))
                    continue;

                // The parent edge reads (parent, child) and the pairing reads (player, partner) — the
                // two directions the service itself documents.
                var (from, to) = kind == RelationshipKind.Parent ? (candidate, player) : (player, candidate);
                if (relationships.TryCreatePair(
                        from, to, kind, RelationshipSource.Seed, 0, out _, out _, out _))
                    return candidate;
            }

            Assert.Fail($"no candidate of {candidates.Count} could be the player's {kind}");
            return Entity.Null;
        }

        /// <summary>The genos's live partner, read off the edge the way the index stores it.</summary>
        private static Entity ExistingPartner(World world, Entity genos)
        {
            var partner = Entity.Null;
            world.Query(new QueryDescription().WithAll<Relationship>(),
                (Entity _, ref Relationship relationship) =>
                {
                    if (partner == Entity.Null &&
                        relationship.From == genos &&
                        relationship.Kind == RelationshipKind.Partner)
                        partner = relationship.To;
                });
            return partner;
        }

        private static void MoveIn(
            World world, Genelife.Economy.EconomyContext economy, Entity genos, Entity household,
            HouseholdRole role, int age, string name)
        {
            world.Get<Alive>(genos) = new Alive(age);
            world.Get<GenName>(genos) = new GenName(name);
            if (world.Has<HouseholdMember>(genos))
                world.Get<HouseholdMember>(genos) = new HouseholdMember(household, role);
            else
                world.Add(genos, new HouseholdMember(household, role));

            // The registry is what the read counts members and pooled cash from, so the move-in goes
            // through it exactly as HousingRepository does.
            economy.Housing.AddMember(genos, household);
        }

        private static void SetWallet(World world, Entity genos, long cents)
        {
            if (world.Has<Wallet>(genos))
                world.Get<Wallet>(genos) = new Wallet(Money.FromCents(cents));
            else
                world.Add(genos, new Wallet(Money.FromCents(cents)));
        }

        private static void SetConsumption(World world, Entity genos, long cents)
        {
            if (world.Has<ConsumptionState>(genos))
                world.Get<ConsumptionState>(genos) = new ConsumptionState
                {
                    LastCycleSpent = Money.FromCents(cents)
                };
            else
                world.Add(genos, new ConsumptionState { LastCycleSpent = Money.FromCents(cents) });
        }

        private static void SetSeat(World world, Entity genos, string position, long salaryPerCycleCents)
        {
            var seat = new Employee(Entity.Null, Entity.Null, position, Money.FromCents(salaryPerCycleCents));
            if (world.Has<Employee>(genos))
                world.Get<Employee>(genos) = seat;
            else
                world.Add(genos, seat);
        }

        private static void Remove<T>(World world, Entity genos) where T : struct
        {
            if (world.Has<T>(genos))
                world.Remove<T>(genos);
        }

        public void Dispose() => Engine.Shutdown();

        public readonly record struct FixtureFacts(
            long TenancyStartTick,
            ulong ParentNetworkId,
            ulong PartnerNetworkId,
            ulong WardNetworkId);
    }
}
