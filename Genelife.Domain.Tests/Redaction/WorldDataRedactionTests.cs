using System.Text.Json;
using Genelife.Api.DTOs;

namespace Genelife.UnitTests.Redaction;

/// <summary>
/// <para><b>These are helper-level tests and yesterday they were green while the wire leaked</b> (GLF-72
/// was reopened for exactly that: <c>/api/data</c> called an older, weaker strip). The route is the
/// surface; the route-level assertions live in <c>Api/WorldDataRouteMoneyTests</c>.</para>
///
/// GLF-72, the PO ruling (2026-12-04): <c>/api/data</c> publishes <b>needs</b> and hides <b>per-genos
/// money</b> for a player. The town is the game; a wallet is not.
///
/// <para><b>Absent is not zero.</b> A <c>0</c> balance is a real fact — a genos can be broke — so sending
/// <c>0</c> to a player would claim a fact we are not publishing. The field is omitted from the wire for a
/// player and present for an operator; the tests below say which is which, in both directions.</para>
///
/// <para><b>A copy, never an edit.</b> The cached payload is shared: a player's read must not empty the
/// admin's view. <c>WithoutPerGenosMoney()</c> clones and replaces only the genoses list and the ledger.</para>
/// </summary>
public sealed class WorldDataRedactionTests
{
    private static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_player_view_has_no_money_and_the_admin_payload_is_untouched()
    {
        var source = Town();

        var player = source.WithoutPerGenosMoney();
        // A second read must be safe too: the redaction is idempotent and never writes back.
        var again = source.WithoutPerGenosMoney();

        Assert.All(player.Genoses, genos =>
        {
            Assert.Null(genos.WalletBalance);
            Assert.Null(genos.SavingsBalance);
        });
        Assert.All(again.Genoses, genos =>
        {
            Assert.Null(genos.WalletBalance);
            Assert.Null(genos.SavingsBalance);
        });

        // The operator's payload still carries the numbers, after both player reads.
        Assert.Equal(400m, source.Genoses[0].WalletBalance);
        Assert.Equal(0m, source.Genoses[1].WalletBalance);
        Assert.Equal(120m, source.Genoses[0].SavingsBalance);
        Assert.Single(source.RecentLedger);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Absence_hides_a_real_zero_as_well_as_a_fortune()
    {
        // A genos with a true 0 and a genos with 400 are indistinguishable to a player: both money fields
        // are absent. That is the ruling's intent — absence means "not yours to see", NOT "broke" — and it
        // is why the field is nullable instead of a sentinel: a 0 would be a fact we did not publish.
        var player = Town().WithoutPerGenosMoney();

        Assert.Null(player.Genoses[0].WalletBalance);
        Assert.Null(player.Genoses[1].WalletBalance);
        Assert.Equal(player.Genoses[0].Name, "Ada");       // names, needs and positions stay: the town is the game
        Assert.Equal(player.Genoses[1].Hunger, 42f);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_field_is_absent_on_the_wire_for_a_player_and_present_for_an_operator()
    {
        var source = Town();

        var playerJson = JsonSerializer.Serialize(source.WithoutPerGenosMoney(), Wire);
        var adminJson = JsonSerializer.Serialize(source, Wire);

        // Absent, not 0: the key does not appear at all in a player's payload.
        Assert.DoesNotContain("walletBalance", playerJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("savingsBalance", playerJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("recentLedger", playerJson, StringComparison.OrdinalIgnoreCase);

        Assert.Contains("\"walletBalance\":400", adminJson.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
        Assert.Contains("\"recentLedger\":[", adminJson.Replace(" ", ""), StringComparison.OrdinalIgnoreCase);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_ledger_section_is_absent_for_a_player_because_an_entry_is_somebody_s_money()
    {
        var player = Town().WithoutPerGenosMoney();

        // /api/economy/ledger is operator-only (#306); /api/data was the same door left ajar. Absent, not
        // empty: an [] would claim "the ledger is empty", which is a fact we are not publishing.
        Assert.Null(player.RecentLedger);
    }

    private static WorldDataStatus Town() => new()
    {
        Tick = 233,
        Genoses =
        {
            new GenosStatus
            {
                NetworkId = 1, Name = "Ada", Hunger = 77f, Energy = 55f, X = 10f, Y = 20f,
                WalletBalance = 400m, SavingsBalance = 120m, TopSkill = "engineering",
            },
            new GenosStatus
            {
                NetworkId = 2, Name = "Bo", Hunger = 42f, Energy = 80f, X = 30f, Y = 40f,
                WalletBalance = 0m, SavingsBalance = 0m,
            },
        },
        RecentLedger =
        {
            new LedgerEntryStatus
            {
                TransactionId = Guid.NewGuid(), Tick = 233, Kind = "Rent", Amount = 15m,
                FromNetworkId = 1, ToNetworkId = 9, Reference = "rent.month",
            },
        },
    };
}
