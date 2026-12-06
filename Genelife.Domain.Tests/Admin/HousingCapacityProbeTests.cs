using System.Text;
using Arch.Core;
using Genelife.Api.Commands;
using Genelife.Api.DTOs;
using Genelife.Api.Services;
using Genelife.Components.Gen;
using Genelife.Components.Housing;
using Genelife.Map;

namespace Genelife.UnitTests.Admin;

/// <summary>
/// GLF-92: <b>why does a fresh life on the default world come out with no household?</b>
///
/// <para>The gate's row 4 (eat-at-home) moved REAL → ABSENT between two merged floors and the failing run
/// said the life had <c>foodUnits = 0</c> and refused every home verb at the grant — yet two runs of the
/// <i>same</i> commits disagreed. The two candidate causes are "the town is full" (no free unit for one
/// more life) and "the grant fails while units exist". This probe answers with numbers: it builds the
/// product world (16,000², 2,500 genoses), onboards one life, ticks the world, then saturates the spare
/// housing with further lives and reports the arrival at which the grant finds nothing.</para>
///
/// <para>It is a <c>Scenario</c> test because it builds the product world; the fast loop excludes the
/// category. It writes its report to <c>/tmp/glf92-probe.txt</c> so the finding is quotable, and asserts the
/// shape a homeless life must have — no household, therefore no home verbs — whichever way it lands.</para>
/// </summary>
public sealed class HousingCapacityProbeTests
{
    private const string PlayerId = "glf92-probe";
    private const int ExtraLives = 25;

    [Fact(Timeout = TestTimeouts.Scenario)]
    [Trait("Category", "Scenario")]
    public void A_fresh_life_on_the_default_world_says_what_the_world_handed_it()
    {
        var engine = new SimulationEngine { MapOptions = MapOptions.Default, AllowProductExtent = true };
        engine.Initialize();
        var generation = engine.GeneratePopulation(2500);

        var housing = engine.Economy!.Housing;
        var totalUnits = housing.UnitsByProperty.Values.Sum(units => units.Count);
        var vacantBefore = housing.VacantUnits().Count();
        var occupiedBefore = housing.HouseholdByUnit.Count;

        // Who else is bidding for the spare units? A genos outside a household will be given one by the
        // assigner, and that household takes a unit the moment it is formed.
        var (genoses, unassigned) = engine.ExecuteWithWorld(world =>
        {
            var total = 0;
            var loose = 0;
            world.Query(in new QueryDescription().WithAll<GenName>(), (Entity entity) =>
            {
                total++;
                if (!world.Has<HouseholdMember>(entity))
                    loose++;
            });
            return (total, loose);
        });

        var networkId = engine.EnsurePlayerGenos(PlayerId);
        var life = engine.BuildPlayerLife(PlayerId);
        Assert.True(engine.NetworkIds.TryGetEntity(new NetworkId(networkId), out var genos));
        var householded = engine.ExecuteWithWorld(world => world.Has<HouseholdMember>(genos));

        var vacantAfter = housing.VacantUnits().Count();
        var occupiedAfter = housing.HouseholdByUnit.Count;

        // The live server keeps ticking, so does the spare housing survive the first seconds?
        var tpd = engine.Economy.Clock.TicksPerDay;
        var samples = new List<string>();
        for (var i = 1; i <= 200; i++)
        {
            engine.Tick(1f / 20f);
            if (i % 20 == 0)
                samples.Add($"tick {i}: vacant={housing.VacantUnits().Count()} occupied={housing.HouseholdByUnit.Count}");
        }

        // Saturate: every arriving player life permanently claims one spare unit. Onboard more lives than
        // there are spare units and watch the one after the last spare come out with nothing.
        var taken = new List<string>();
        var homelessAt = -1;
        for (var i = 1; i <= ExtraLives; i++)
        {
            var id = $"glf92-probe-{i}";
            engine.EnsurePlayerGenos(id);
            var status = engine.BuildPlayerLife(id);
            var housed = status?.Housing?.Housed == true;
            if (!housed && homelessAt < 0)
                homelessAt = i;
            taken.Add($"{id}: housed={housed} vacantNow={housing.VacantUnits().Count()}");
        }

        var lastId = $"glf92-probe-{Math.Max(1, homelessAt)}";
        var hungry = homelessAt > 0 ? engine.BuildPlayerLife(lastId) : life;
        var catalogue = homelessAt > 0 ? engine.BuildPlayerActionCatalogue(lastId) : null;
        var homeKinds = catalogue?.Entries
            .Where(entry => entry.Available &&
                            (entry.Kind == PlayerActionKind.ConsumeItem || entry.Kind == PlayerActionKind.Sleep ||
                             entry.Kind == PlayerActionKind.GoHome || entry.Kind == PlayerActionKind.UseToilet ||
                             entry.Kind == PlayerActionKind.Shower))
            .Select(entry => entry.Kind)
            .ToList() ?? new List<PlayerActionKind>();

        var report = new StringBuilder()
            .AppendLine("GLF-92 housing-capacity probe — default world (16,000², seed 1)")
            .AppendLine($"generated       : {generation.Total} genoses, {generation.Households} households")
            .AppendLine($"housing units   : {totalUnits} total, {occupiedBefore} occupied, {vacantBefore} vacant (before onboarding)")
            .AppendLine($"spare rate      : {(double)SeedVacancy(engine):P2} of households (HousingOptions.SeedVacancyRate)")
            .AppendLine($"genoses         : {genoses} minted, {unassigned} NOT in a household")
            .AppendLine($"ticksPerDay     : {tpd}")
            .AppendLine($"first life      : networkId={networkId} householded={householded} " +
                        $"housing={(life?.Housing is null ? "null (no home)" : $"housed foodUnits={life.Housing.FoodUnits} tier={life.Housing.Tier}")} " +
                        $"seatSearch={(life?.Employment?.SeatSearch is null ? "null" : $"{life.Employment.SeatSearch.Outcome} openings={life.Employment.SeatSearch.Openings} nearest={life.Employment.SeatSearch.NearestTilesStraightLine}")}")
            .AppendLine($"after it        : {occupiedAfter} occupied, {vacantAfter} vacant")
            .AppendLine("first 200 ticks (one arriving life onboarded):")
            .Append(string.Join(Environment.NewLine, samples.Select(line => "  " + line)) + Environment.NewLine)
            .AppendLine($"saturation sweep — {ExtraLives} further lives:")
            .Append(string.Join(Environment.NewLine, taken.Select(line => "  " + line)) + Environment.NewLine)
            .AppendLine($"first homeless  : life #{homelessAt}")
            .AppendLine($"its housing     : {(hungry?.Housing is null ? "null (no home — no pantry, no door)" : $"foodUnits={hungry.Housing.FoodUnits}")}")
            .AppendLine($"its home kinds  : [{string.Join(", ", homeKinds.Select(kind => kind.ToString()))}] (available)")
            .AppendLine($"verdict         : {(householded ? "GRANTED" : "TOWN FULL AT BOOT")} · " +
                        (homelessAt > 0
                            ? $"GRANT HOLDS UNTIL THE SPARE RUNS OUT (spare={vacantBefore}, first homeless arrival #{homelessAt})"
                            : $"SPARE NEVER RAN OUT IN {ExtraLives} EXTRA LIVES"))
            .ToString();

        File.WriteAllText("/tmp/glf92-probe.txt", report);

        // Internally consistent whichever way the measurement lands.
        Assert.True(vacantBefore + occupiedBefore <= totalUnits);
        Assert.True(genoses >= 2500);
        // The shape the gate saw: a life with no unit has no household and therefore no home verbs.
        if (homelessAt > 0)
        {
            Assert.False(hungry!.Housing!.Housed);
            Assert.Equal(0, hungry.Housing.FoodUnits);
            Assert.DoesNotContain(PlayerActionKind.Sleep, homeKinds);
        }

        engine.Shutdown();
    }

    private static decimal SeedVacancy(SimulationEngine engine) =>
        engine.Economy!.HousingOptions.SeedVacancyRate;
}
