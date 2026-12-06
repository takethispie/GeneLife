using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Arch.Core;
using Genelife.Api.Services;
using Genelife.Components.Company;
using Genelife.Components.Consumption;
using Genelife.Components.Employment;
using Genelife.Components.Family;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Components.Life;
using Genelife.Components.Map;
using Genelife.Map;

namespace Genelife.UnitTests.Admin;

/// <summary>
/// Pins the <b>population</b> half of a freshly generated world the way
/// <see cref="Genelife.UnitTests.Map.MapGenerationGoldenTests"/> pins the map half.
///
/// <para><b>Why a second signature.</b> The map digest covers terrain, roads and lots — it cannot
/// see which genos got which household, which unit, which seat, or where a building was sited
/// inside a lot. Those are the outputs of <see cref="PopulationGenerator"/>, and their
/// <i>order</i> is part of what a seed means: the same 2 500 genoses dealt in a different order is
/// a different world even when every count matches. This test hashes that world.</para>
///
/// <para><b>What it pins, and why 300 genoses.</b> The canonical dump below is one line per
/// observable: every building placement, every genos (network id, name, age, cash, lifecycle
/// stage, household, role, unit, tile, aptitude), every employment record, job seeker, pension and
/// retirement income, every household, housing unit, arrival-reserve marker, company, office,
/// posting, seat and school, plus the relationship edges — sorted by ordinal string so dictionary
/// and archetype iteration order cannot leak in, and formatted invariantly so a CI machine with a
/// comma decimal separator hashes the same text.</para>
///
/// <para>The pin was taken at <b>300 genoses, seed 1, the product extent</b> (16 000²) because that
/// was the largest population the <i>pre-optimisation</i> generator could be measured end to end:
/// 300 genoses took 870 s, and at 2 500 the pre-<c>perf/takethispie/cold-worldgen-hot-paths</c>
/// generator did not finish in 35 minutes. That ceiling is historical. The cut-over to dense
/// generation at creation (#339, <c>docs/tickets/0006-bulk-map-generation-at-creation.md</c>) makes
/// a 2 500-genos product world a matter of minutes, so raising <c>Population</c> to the product
/// population is now a live choice for whoever fixes
/// <c>docs/tickets/0001-a-fresh-town-has-no-jobs.md</c> — a decision about what the pin should
/// cover, not a constraint this test is stuck with. It is the world <c>develop</c> produced
/// before <c>perf/takethispie/cold-worldgen-hot-paths</c>, and it hashed to
/// <c>A56F3C4C7ACAE0492EE15904DC38E1E056F3585FB54AA26BE1A1644959C89E80</c> both before and
/// after the placement-cursor, DirectHire, office-lookup and lot-index changes. Re-pin
/// deliberately, in the same commit as the change that moves the world, exactly as the map digests
/// are re-pinned.</para>
///
/// <para><b>It is a <c>Scenario</c> test</b>: it builds the product world, so the fast loop
/// (<c>-trait- "Category=Scenario"</c>) does not run it.</para>
///
/// <para><b>The zero is real.</b> At this size the town has no companies: every office site search
/// (GLF-83's <c>TryPlaceNear</c>, 64 tiles around a home anchor) fails on the product extent's
/// sparse road network and the company is skipped, so nobody is employed. That is a pre-existing
/// siting defect, not something these optimisations caused — the pin exists to prove the
/// optimisation did not move the world, and this digest must be re-pinned when siting is fixed.</para>
/// </summary>
[Trait("Category", "Scenario")]
public sealed class PopulationGenerationGoldenTests
{
    private const int Population = 300;
    private const int Seed = 1;

    /// <summary>The world <c>develop</c> generated for <see cref="Population"/> genoses, seed 1.</summary>
    private const string ExpectedWorldDigest =
        "A56F3C4C7ACAE0492EE15904DC38E1E056F3585FB54AA26BE1A1644959C89E80";

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_seeded_world_is_byte_identical()
    {
        var engine = new SimulationEngine { MapOptions = MapOptions.Default, AllowProductExtent = true, RandomSeed = Seed };
        engine.Initialize();
        var result = engine.GeneratePopulation(Population, Seed);

        var world = engine.MapContext!.World;
        var economy = engine.Economy!;
        var map = engine.MapContext.Map;
        var lines = new List<string>();

        foreach (var (id, placement) in map.Placements)
        {
            lines.Add(Line("placement", id.Value, placement.Kind, Coord(placement.Anchor),
                $"{placement.Footprint.Width}x{placement.Footprint.Height}", Coord(placement.Entry), placement.Rotation));
        }

        world.Query(in new QueryDescription().WithAll<GenName, NetworkId>(),
            (Entity entity, ref GenName name, ref NetworkId nid) =>
            {
                var age = world.Has<Alive>(entity) ? world.Get<Alive>(entity).Age : -1;
                var cash = world.Has<Wallet>(entity) ? world.Get<Wallet>(entity).Balance.Cents : 0;
                var stage = world.Has<Lifecycle>(entity) ? world.Get<Lifecycle>(entity).Stage : default;
                var household = "-";
                var role = "-";
                var unit = "-";
                if (world.Has<HouseholdMember>(entity))
                {
                    var member = world.Get<HouseholdMember>(entity);
                    household = Nid(world, member.Household).ToString(CultureInfo.InvariantCulture);
                    role = member.Role.ToString();
                    var assigned = economy.Housing.UnitOf(member.Household);
                    if (assigned != Entity.Null)
                        unit = Nid(world, assigned).ToString(CultureInfo.InvariantCulture);
                }

                var tile = world.Has<TilePosition>(entity) ? Coord(world.Get<TilePosition>(entity).Tile) : "-";
                var aptitude = world.Has<Traits>(entity) ? world.Get<Traits>(entity).Aptitude.ToString() : "-";
                lines.Add(Line("genos", nid.Value, name.Name, age, cash, stage, household, role, unit, tile, aptitude));

                if (world.Has<Employee>(entity))
                {
                    var employee = world.Get<Employee>(entity);
                    lines.Add(Line("employee", nid.Value, Nid(world, employee.Company), Nid(world, employee.Office),
                        employee.Position, employee.SalaryPerCycle.Cents, employee.Seniority, employee.HiredAtTick));
                }

                if (world.Has<JobSeeker>(entity))
                {
                    var seeker = world.Get<JobSeeker>(entity);
                    lines.Add(Line("jobseeker", nid.Value, seeker.Skills, seeker.DesiredSalary.Cents));
                }

                if (world.Has<PensionAccount>(entity))
                {
                    var pension = world.Get<PensionAccount>(entity);
                    lines.Add(Line("pension", nid.Value, pension.EmployeeContributions.Cents,
                        pension.EmployerContributions.Cents, pension.ContributingCycles));
                }

                if (world.Has<RetirementIncome>(entity))
                {
                    var income = world.Get<RetirementIncome>(entity);
                    lines.Add(Line("retirement", nid.Value, income.MonthlyPension.Cents, income.StartedTick,
                        income.FundReference, income.MeansTested));
                }
            });

        world.Query(in new QueryDescription().WithAll<Household, NetworkId>(),
            (Entity entity, ref Household household, ref NetworkId nid) =>
            {
                var unit = economy.Housing.UnitOf(entity);
                lines.Add(Line("household", nid.Value, Nid(world, household.Head), Nid(world, unit),
                    household.MemberCount, household.Tenure));
            });

        world.Query(in new QueryDescription().WithAll<HousingUnit, NetworkId>(),
            (Entity entity, ref HousingUnit unit, ref NetworkId nid) =>
            {
                lines.Add(Line("unit", nid.Value, Nid(world, unit.Property), unit.UnitNumber, unit.Tier,
                    unit.Capacity, unit.BaseRent.Cents, unit.Condition, unit.IsVacant, Nid(world, unit.Owner),
                    unit.PurchasePrice.Cents));
                if (world.Has<Genelife.Components.Housing.HeldForArrival>(entity))
                    lines.Add(Line("unit-held", nid.Value));
            });

        world.Query(in new QueryDescription().WithAll<CompanyName, NetworkId>(),
            (Entity entity, ref CompanyName name, ref NetworkId nid) =>
                lines.Add(Line("company", nid.Value, name.Name)));

        world.Query(in new QueryDescription().WithAll<Office, NetworkId>(),
            (Entity entity, ref Office office, ref NetworkId nid) =>
                lines.Add(Line("office", nid.Value, Nid(world, office.Company), office.SeatsUsed, office.Capacity)));

        world.Query(in new QueryDescription().WithAll<JobPosting, NetworkId>(),
            (Entity entity, ref JobPosting posting, ref NetworkId nid) =>
                lines.Add(Line("posting", nid.Value, Nid(world, posting.Company), Nid(world, posting.Office),
                    posting.Position, posting.SalaryPerCycle.Cents, posting.Requirements, posting.OpenSeats,
                    posting.TotalSeats, posting.PostedAtTick, posting.IsClosed)));

        world.Query(in new QueryDescription().WithAll<OpenPosition>(),
            (Entity entity, ref OpenPosition seat) =>
                lines.Add(Line("seat", Nid(world, seat.Posting),
                    world.Has<Genelife.Components.Employment.HeldForArrival>(entity))));

        world.Query(in new QueryDescription().WithAll<School, NetworkId>(),
            (Entity entity, ref School school, ref NetworkId nid) =>
                lines.Add(Line("school", nid.Value, school.Name, school.District, school.Capacity,
                    school.Quality, school.Emphasis)));

        lines.Sort(StringComparer.Ordinal);
        var digest = Digest(string.Join("\n", lines));

        var edges = new List<string>();
        world.Query(in new QueryDescription().WithAll<Relationship>(),
            (Entity entity, ref Relationship relationship) =>
                edges.Add($"{Nid(world, relationship.From)}->{Nid(world, relationship.To)}:{relationship.Kind}:{relationship.SinceTick}"));
        edges.Sort(StringComparer.Ordinal);
        var relationshipDigest = Digest(string.Join("\n", edges));

        // Readable shape first: a failure says which output moved, not only that a hash did.
        Assert.Equal(Population, result.Total);
        Assert.Equal(66, result.Education);
        Assert.Equal(165, result.Work);
        Assert.Equal(46, result.Retirement);
        Assert.Equal(23, result.Elderly);
        Assert.Equal(2, result.Schools);
        Assert.Equal(234, result.Households);
        Assert.Equal(234, result.Housed);

        Assert.Equal(ExpectedWorldDigest, digest);
        Assert.Equal(1082, lines.Count);
        Assert.Equal("2B1A672CE41128B4232BAEA4EE24FE20396EAD0F4ECCCD139B773BDB565C6625", relationshipDigest);
    }

    private static string Coord(TileCoord tile) =>
        string.Create(CultureInfo.InvariantCulture, $"{tile.X},{tile.Y}");

    private static string Line(params object[] fields) =>
        string.Join('|', fields.Select(Format));

    private static string Format(object field) => field switch
    {
        null => "-",
        string text => text,
        int value => value.ToString(CultureInfo.InvariantCulture),
        long value => value.ToString(CultureInfo.InvariantCulture),
        ulong value => value.ToString(CultureInfo.InvariantCulture),
        bool value => value ? "1" : "0",
        float value => value.ToString("R", CultureInfo.InvariantCulture),
        _ => field.ToString() ?? "-"
    };

    private static string Digest(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static ulong Nid(World world, Entity entity) =>
        entity == Entity.Null
            ? 0
            : world.Has<NetworkId>(entity)
                ? world.Get<NetworkId>(entity).Value
                : (ulong)entity.Id;
}
