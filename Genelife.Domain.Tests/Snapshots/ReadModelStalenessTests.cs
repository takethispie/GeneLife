using Genelife.Api.Models;

namespace Genelife.UnitTests.Snapshots;

/// <summary>
/// Read-model twin of the snapshot DTO guards. <see cref="DtoGuard"/> reflects over a DTO so an
/// omitted delta comparison fails naming the field; these tests reflect over each Marten read
/// model and fail naming any field a producer stops writing. A read-model field with no producer
/// write is served stale with nothing to notice — the failure the <c>CompaniesEqual</c> omission
/// produced on the client, transposed to the projection and save layers.
///
/// Two assertions per read model:
/// <list type="bullet">
/// <item>Per producer — <see cref="ProjectionGuard.FieldsWrittenByProjectionClass"/> /
/// <see cref="ProjectionGuard.FieldsWrittenBySaveProducer"/> — so dropping one write from one
/// producer fails even when another producer still writes that field (the event-sourced rebuild
/// and the live save are separate staleness surfaces).</item>
/// <item>Union — no field may be written by <em>no</em> producer.</item>
/// </list>
///
/// The covered read models and the fields deliberately left uncovered are recorded with reasons in
/// <see cref="ProducerCoverage"/> below and summarised in <c>docs/plans/ROADMAP.md</c> §3
/// (persistence durability). The V7 track summary this comment used to cite was compacted into
/// that section, so the pointer names the document that exists.
/// </summary>
public class ReadModelStalenessTests
{
    private const string SaveProducer = "WorldSaveService.Build";

    /// <summary>
    /// One row per (producer, read model): the fields that producer does <em>not</em> write. Each
    /// gap has a reason — the producer's twin covers it (the event-sourced projection fills what
    /// the live save leaves blank, and vice versa), or no producer writes it yet. A field that
    /// moves into or out of either column changes this list and fails the test naming it, so the
    /// two producers cannot silently drift apart.
    /// </summary>
    public static IEnumerable<object[]> ProducerCoverage()
    {
        // GenosProjection replays events; it does not see the housing/employment/player/appearance
        // state (or the position) the live save reads straight off the world — no event carries a
        // genos' building id, unit number or job position — and no producer writes SkillTotal yet.
        yield return
        [
            "GenosProjection", typeof(GenosDocument),
            new[]
            {
                "AgeBand", "BodyFrame", "Expression", "EyeColor", "HairColor", "HairStyle", "HeightScale",
                "HouseholdNetworkId", "HousingBuildingNetworkId", "HousingTier", "HousingUnitNetworkId",
                "HousingUnitNumber", "IsPlayerControlled", "JobPosition", "PlayerId", "SkillTotal", "Tenure",
                "TileX", "TileY", "WorkplaceBuildingNetworkId", "X", "Y"
            }
        ];

        // The live save reads the world directly; it does not derive Stage/Health/Seniority (the
        // projection owns those), and no producer writes SkillTotal.
        yield return [SaveProducer, typeof(GenosDocument), new[] { "Health", "Seniority", "SkillTotal", "Stage" }];

        yield return [SaveProducer, typeof(CompanyDocument), Array.Empty<string>()];

        // CompanyProjection maintains identity and headcount; the live save reads the financials
        // from the company account, so the projection never writes them.
        yield return
        [
            "CompanyProjection", typeof(CompanyDocument),
            new[] { "Arrears", "Balance", "OfficeCount", "ReservedForPayroll", "RevenueLastCycle", "Solvency", "WagesLastCycle" }
        ];

        yield return ["MapProjection", typeof(MapDocument), Array.Empty<string>()];
        yield return ["MapProjection", typeof(BuildingDocument), Array.Empty<string>()];
        yield return ["FamilyProjection", typeof(FamilyDocument), new[] { "Sex" }];
        yield return ["FamilyProjection", typeof(FamilyAdminActionDocument), new[] { "CreatedAt" }];
        yield return ["RelationshipProjection", typeof(RelationshipDocument), Array.Empty<string>()];
        yield return ["PregnancyProjection", typeof(PregnancyDocument), new[] { "CareArrearsCents", "CarePaidCents", "Source" }];
        yield return ["ChildProjection", typeof(ChildDocument), Array.Empty<string>()];
        yield return ["HouseholdCompositionProjection", typeof(HouseholdCompositionDocument), Array.Empty<string>()];
        yield return ["EstateProjection", typeof(EstateDocument), Array.Empty<string>()];
        yield return ["PlayerProjection", typeof(PlayerDocument), Array.Empty<string>()];
    }

    [Theory(Timeout = TestTimeouts.FastLoop)]
    [MemberData(nameof(ProducerCoverage))]
    public void Producer_writes_every_read_model_field_except_documented_gaps(
        string producer, Type readModel, string[] documentedGaps)
    {
        var uncovered = ProjectionGuard.UncoveredFields(readModel, WrittenBy(producer));

        Assert.True(
            uncovered.SequenceEqual(documentedGaps),
            $"{producer} -> {readModel.Name} coverage changed.{Environment.NewLine}" +
            $"  documented gaps: [{string.Join(", ", documentedGaps)}]{Environment.NewLine}" +
            $"  actual gaps:     [{string.Join(", ", uncovered)}]{Environment.NewLine}" +
            "A field a producer stops writing is served stale without error: restore the write, or record the gap here and in the track summary with its reason.");
    }

    /// <summary>
    /// Union coverage: a read-model field that no producer writes is served at its default
    /// forever. Only genuine orphans appear here.
    /// </summary>
    [Theory(Timeout = TestTimeouts.FastLoop)]
    [InlineData(typeof(GenosDocument), new[] { "SkillTotal" })]
    [InlineData(typeof(CompanyDocument), new string[0])]
    public void No_read_model_field_is_orphaned_from_every_producer(Type readModel, string[] orphans)
    {
        var uncovered = ProjectionGuard.UncoveredFields(
            readModel,
            ProjectionGuard.FieldsWrittenByProjectionClass(ProducerFor(readModel)),
            ProjectionGuard.FieldsWrittenBySaveProducer());

        Assert.True(
            uncovered.SequenceEqual(orphans),
            $"{readModel.Name} has fields no producer writes: [{string.Join(", ", uncovered)}].");
    }

    /// <summary>
    /// The producer-side control: a projection definition that stops writing a field must be
    /// reported by name. This is the exact failure the guard exists to catch, proven rather than
    /// asserted.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void A_projection_that_stops_writing_a_field_is_reported_by_name()
    {
        // A GenosProjection whose needs handler has lost the Hunger write.
        const string source = """
            namespace Example;

            public partial class GenosProjection
            {
                public void Project(object e, object ops)
                {
                    var doc = new GenosDocument();
                    doc.Energy = 1f;
                    doc.Hygiene = 2f;
                }
            }
            """;

        var written = ProjectionGuard.FieldsWrittenByProjectionClass("GenosProjection", source);
        var uncovered = ProjectionGuard.UncoveredFields(typeof(GenosDocument), written);

        Assert.Contains("Hunger", uncovered);
        Assert.DoesNotContain("Energy", uncovered);
        Assert.DoesNotContain("Hygiene", uncovered);
    }

    /// <summary>
    /// Every read-model type must be either guarded above or named here as deliberately uncovered.
    /// A new document type nobody guards fails this, so coverage can never be assumed.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Every_read_model_type_is_either_guarded_or_named_as_uncovered()
    {
        var guarded = ProducerCoverage().Select(row => ((Type)row[1]).Name);

        // Written directly by ChatStore / MartenSocialAuditStore (ad-hoc document writes, not a
        // Marten projection or the world save), so no projection guard covers them; see the track
        // summary. Named here rather than implied.
        var namedUncovered = new[]
        {
            nameof(ChatMessageDocument),
            nameof(SocialReportDocument),
            nameof(ModerationActionDocument)
        };

        var onDisk = typeof(GenosDocument).Assembly.GetTypes()
            .Where(type => type.Namespace == "Genelife.Api.Models"
                           && type.IsClass
                           && type.Name.EndsWith("Document", StringComparison.Ordinal))
            .Select(type => type.Name);

        Assert.Equal(
            onDisk.OrderBy(name => name, StringComparer.Ordinal),
            guarded.Concat(namedUncovered).Distinct().OrderBy(name => name, StringComparer.Ordinal));
    }

    /// <summary>
    /// The probe must fail loudly rather than silently pass when a read-model field is of a value
    /// type it does not know how to reason about — the same contract as <see cref="DtoGuard"/>'s
    /// perturbation table.
    /// </summary>
    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_probe_fails_loudly_on_a_value_type_it_does_not_know()
    {
        var exception = Assert.Throws<InvalidOperationException>(() => DtoGuard.EnsureProbeable(typeof(Version)));

        Assert.Contains("Version", exception.Message, StringComparison.Ordinal);
    }

    private static IReadOnlySet<string> WrittenBy(string producer) =>
        producer == SaveProducer
            ? ProjectionGuard.FieldsWrittenBySaveProducer()
            : ProjectionGuard.FieldsWrittenByProjectionClass(producer);

    private static string ProducerFor(Type readModel) => readModel switch
    {
        _ when readModel == typeof(GenosDocument) => "GenosProjection",
        _ when readModel == typeof(CompanyDocument) => "CompanyProjection",
        _ => throw new InvalidOperationException($"{readModel.Name} has no registered projection producer.")
    };
}
