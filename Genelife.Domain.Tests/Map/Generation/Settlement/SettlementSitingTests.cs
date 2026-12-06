using Genelife.Map;
using Genelife.Map.Generation;
using Genelife.Map.Generation.Settlement;
using Genelife.Map.Generation.Terrain;

namespace Genelife.UnitTests.Map.Generation.Settlement;

/// <summary>
/// World-generation pass 6 — settlement siting
/// (<c>docs/archive/world-generation/02-settlements-and-zoning/README.md</c> §3). The measured
/// properties are the §3.2 ladder, the rank-dependent spacing, and the §3.3 footprint descriptor.
/// </summary>
/// <para>
/// <b>Scenario, not fast loop.</b> Settlement siting is measured on the product extent
/// (<c>Extent = 16000</c>): the siting rule reads the whole world's terrain and road model, so these are
/// world-generation tests, not unit tests.
/// </para>
[Trait("Category", "Scenario")]
public class SettlementSitingTests
{
    private const int Extent = 16000;
    private const ulong Seed = 20261130;

    private static SettlementSitingModel Build() => Build(Seed);

    private static SettlementSitingModel Build(ulong seed)
    {
        var bounds = new MapOptions { Seed = (int)seed, Width = Extent, Height = Extent }.Bounds;
        var terrain = TerrainModelBuilder.Build(bounds, seed, null);
        return SettlementSitingBuilder.Build(terrain, seed);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_siting_ladder_is_placed_in_rank_order()
    {
        var model = Build();
        var counts = new Dictionary<Rank, int>();
        foreach (var rank in Ranks.All)
            counts[rank] = model.Settlements.Count(s => s.Rank == rank);

        // §3.2's "expected count, 16k world" column, as narrowed by README §10 ("1 primary city +
        // 3-6 secondary towns + scattered hamlets"). Spacing can only ever make a rank fall short.
        Assert.Equal(1, counts[Rank.City]);
        Assert.Equal(Ranks.TargetCount(Rank.Town), counts[Rank.Town]);
        Assert.Equal(Ranks.TargetCount(Rank.Village), counts[Rank.Village]);
        Assert.Equal(Ranks.TargetCount(Rank.Hamlet), counts[Rank.Hamlet]);
        Assert.Equal(0, counts[Rank.Metropolis]);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_siting_order_is_high_rank_first()
    {
        var model = Build();
        // §3.2 places the top of the ladder first, so the array is rank-descending: a settlement is never
        // accepted before a higher-order one it would have to keep its distance from.
        for (var i = 1; i < model.Settlements.Length; i++)
            Assert.True(model.Settlements[i].Rank <= model.Settlements[i - 1].Rank);
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Every_pair_respects_the_minimum_spacing_and_the_separation_belt()
    {
        var model = Build();
        var s = model.Settlements;

        for (var i = 0; i < s.Length; i++)
        {
            for (var j = i + 1; j < s.Length; j++)
            {
                var dx = (long)s[i].X - s[j].X;
                var dy = (long)s[i].Y - s[j].Y;
                var distance = Math.Sqrt((double)dx * dx + (double)dy * dy);

                // The lower-ranked of the pair was placed second, so it needed its OWN rank's minimum
                // spacing, plus the hard separation belt (2.2 × sum of radii, §3.2 pitfall #3).
                var lower = s[i].Rank <= s[j].Rank ? s[i] : s[j];
                var spacing = Ranks.MinSpacing(lower.Rank);
                var belt = 2.2 * (s[i].Radius + s[j].Radius);
                var need = Math.Max(spacing, belt);

                Assert.True(
                    distance >= need - 1,
                    $"{Ranks.Name(s[i].Rank)} at ({s[i].X},{s[i].Y}) and {Ranks.Name(s[j].Rank)} at ({s[j].X},{s[j].Y}) " +
                    $"are {distance:F0} apart, under the required {need:F0}.");
            }
        }
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Built_up_areas_never_touch()
    {
        var model = Build();
        var s = model.Settlements;

        for (var i = 0; i < s.Length; i++)
        for (var j = i + 1; j < s.Length; j++)
        {
            var dx = (long)s[i].X - s[j].X;
            var dy = (long)s[i].Y - s[j].Y;
            var distance = Math.Sqrt((double)dx * dx + (double)dy * dy);
            Assert.True(distance > s[i].Radius + s[j].Radius, "§3.2: built-up discs must not overlap.");
        }
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void The_footprint_descriptor_is_not_a_disc()
    {
        var model = Build();

        // §3.3: elongation and multiple nuclei are what stop a settlement being a circle. At least some of
        // the map must show both, or the descriptor is doing nothing.
        Assert.Contains(model.Settlements, s => s.Aspect > 1.4f);
        Assert.Contains(model.Settlements, s => s.Nuclei.Length > 1);
        Assert.All(model.Settlements, s => Assert.True(s.Nuclei.Length >= 1 && s.Aspect >= 1f && s.Radius > 0));
    }

    [Fact(Timeout = TestTimeouts.Scenario)]
    public void Siting_is_deterministic()
    {
        var a = Build();
        var b = Build();

        Assert.Equal(a.Settlements.Length, b.Settlements.Length);
        for (var i = 0; i < a.Settlements.Length; i++)
        {
            Assert.Equal(a.Settlements[i].X, b.Settlements[i].X);
            Assert.Equal(a.Settlements[i].Y, b.Settlements[i].Y);
            Assert.Equal(a.Settlements[i].Rank, b.Settlements[i].Rank);
            Assert.Equal(a.Settlements[i].Radius, b.Settlements[i].Radius);
        }
    }
}
