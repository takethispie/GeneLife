using Genelife.Api.Persistence;

namespace Genelife.UnitTests.Persistence;

public class SnapshotMigrationTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Upgrade_FromV15_SeedsThisCycleAccumulatorsFromLastCycle()
    {
        var state = new PersistedWorldState
        {
            SchemaVersion = 15,
            Companies =
            [
                new PersistedCompany
                {
                    RevenueLastCycleCents = 900,
                    WagesLastCycleCents = 700,
                    CostsLastCycleCents = 50,
                    InterestPaidLastCycleCents = 10
                }
            ]
        };

        SnapshotMigrations.Upgrade(state, 15);

        var company = Assert.Single(state.Companies);
        Assert.Equal(900, company.RevenueThisCycleCents);
        Assert.Equal(700, company.WagesThisCycleCents);
        Assert.Equal(50, company.CostsThisCycleCents);
        Assert.Equal(10, company.InterestPaidThisCycleCents);
        Assert.Equal(19, PersistedWorldState.CurrentSchemaVersion);
        Assert.Equal(19, state.SchemaVersion);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Upgrade_FromV18_MapLessSave_DoesNotSynthesiseAWorld()
    {
        var state = new PersistedWorldState
        {
            SchemaVersion = 18,
            Map = new PersistedMap()
        };

        SnapshotMigrations.Upgrade(state, 18);

        Assert.Equal(19, state.SchemaVersion);
        Assert.Equal(string.Empty, state.Map.CanonicalSignature);
        Assert.Null(state.Map.Spec);
        Assert.Equal(0, state.Map.EditRevision);
        Assert.Empty(state.Map.ChunkRevisions);
        Assert.Empty(state.Map.BakedChunks);
        Assert.Empty(state.Map.Journal);
    }
}
