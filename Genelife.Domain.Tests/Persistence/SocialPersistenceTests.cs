using Genelife.Api.Persistence;
using Genelife.Api.Services;
using Genelife.Social;

namespace Genelife.UnitTests.Persistence;

public class SocialPersistenceTests
{
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void AuditStoreRebuildsReportsForANewGraphInstance()
    {
        var audit = new InMemorySocialAuditStore();
        var first = new SocialGraphService(auditStore: audit);
        var report = first.Report("bob", "alice", ReportReason.Spam, null, "evidence", tick: 1);
        Assert.True(report.Accepted);
        Assert.True(first.SetReportStatus(report.Report!.Id, ReportStatus.Resolved));

        var second = new SocialGraphService(auditStore: audit);
        var rebuilt = Assert.Single(second.Reports());
        Assert.Equal(report.Report.Id, rebuilt.Id);
        Assert.Equal(ReportStatus.Resolved, rebuilt.Status);
        Assert.Equal("evidence", rebuilt.Evidence);
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void ChatAndReportsAreNotPartOfTheWorldSnapshot()
    {
        var properties = typeof(PersistedWorldState).GetProperties().Select(property => property.Name);
        Assert.DoesNotContain(properties, name => name.Contains("Chat", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(properties, name => name.Contains("Report", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(properties, name => name.Contains("ModerationAction", StringComparison.OrdinalIgnoreCase));
        // P2: not only chat and reports — the save carries no social collection at all. The blob's edges,
        // requests, settings and restrictions left the payload with the 22 entity collections.
        Assert.DoesNotContain(properties, name => name.StartsWith("Social", StringComparison.Ordinal));
    }
}
