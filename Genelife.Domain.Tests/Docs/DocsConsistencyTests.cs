using System.Reflection;
using System.Text.RegularExpressions;
using Genelife.Api.Commands;

namespace Genelife.UnitTests.Docs;

/// <summary>
/// Fails when the roadmap or an architecture status page drifts from the code. These
/// are deliberately narrow: each assertion names a path or a claim that a cleanup
/// changed, so a future revert or rename breaks the test instead of sending the next
/// engineer to a code path or document that no longer exists.
///
/// The versioned roadmaps and the release roadmaps were compacted into the single
/// <c>docs/plans/ROADMAP.md</c>; the checks that read their pages now read that one
/// document, and a check whose subject no longer exists is removed with its reason.
/// </summary>
[Trait("Category", "Documentation")]
public class DocsConsistencyTests
{
    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "GeneLife.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }

    private static string Read(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), relativePath));

    [Fact]
    public void No_feature_flag_or_conditional_architecture_path_remains()
    {
        Assert.DoesNotContain("FeatureFlags", Read("Genelife.API/appsettings.json"));
        Assert.DoesNotContain("FeatureFlags", Read("Genelife.API/Program.cs"));
        Assert.DoesNotContain("useWolverineEndpoints", Read("Genelife.API/Program.cs"));
        Assert.DoesNotContain("useMartenReads", Read("Genelife.API/Program.cs"));
    }

    [Fact]
    public void Legacy_endpoint_and_saga_files_are_gone()
    {
        var removed = new[]
        {
            "Genelife.API/Endpoints/AuthEndpoints.cs",
            "Genelife.API/Endpoints/SimulationEndpoints.cs",
            "Genelife.API/Endpoints/CompanyEndpoints.cs",
            "Genelife.API/Endpoints/WorldDataEndpoints.cs",
            "Genelife.API/Sagas/HiringSaga.cs",
            "Genelife.API/Sagas/HiringState.cs"
        };

        foreach (var path in removed)
            Assert.False(File.Exists(Path.Combine(RepositoryRoot(), path)), $"{path} should be removed");
    }

    [Fact]
    public void Moved_routes_are_declared_on_wolverine_endpoints()
    {
        var endpoints = string.Concat(Directory
            .GetFiles(Path.Combine(RepositoryRoot(), "Genelife.API/Endpoints/Wolverine"), "*.cs")
            .Select(File.ReadAllText));

        foreach (var route in new[]
                 {
                     "/api/auth/token",
                     "/api/auth/local-admin",
                     "/api/simulation/start",
                     "/api/simulation/stop",
                     "/api/simulation/status",
                     "/api/simulation/metrics",
                     "/api/simulation/genoses",
                     "/api/simulation/save",
                     "/api/simulation/restore",
                     "/api/data",
                     "/api/map/create",
                     "/api/map/buildings/{networkId}/relocate"
                 })
            Assert.Contains(route, endpoints);
    }

    [Fact]
    public void Roadmap_documents_relocation_and_default_animation()
    {
        // V2's status page is gone: its delivered state is now the V2 row of the one roadmap, so
        // the same two questions (is relocation delivered; is commute animation default-on?) are
        // asked of the roadmap instead of a deleted page.
        var roadmap = Read("docs/plans/ROADMAP.md");

        Assert.Contains("RelocateBuildingCommand", roadmap);
        Assert.Contains("default-on", roadmap);
        Assert.DoesNotContain("does not yet support relocation", roadmap);
        Assert.DoesNotContain("`CommuteMode.Animate` is opt-in", roadmap);
    }

    /// <summary>
    /// The check this replaces enumerated three versioned roadmap STATUS pages. That subject no
    /// longer exists: the roadmaps were compacted into one document, and their full text lives in
    /// git history. The question "does a completed roadmap's status exist?" is now "does the one
    /// roadmap exist and carry the compressed delivered record plus the history note?" — answered
    /// here without naming the deleted paths, which are intentionally absent from the tree.
    /// </summary>
    [Fact]
    public void The_one_roadmap_exists_and_records_the_compacted_history()
    {
        var roadmapPath = Path.Combine(RepositoryRoot(), "docs/plans/ROADMAP.md");
        Assert.True(File.Exists(roadmapPath), "docs/plans/ROADMAP.md");

        var roadmap = File.ReadAllText(roadmapPath);
        Assert.Contains("5984fb3", roadmap);
        Assert.Contains("Do not restore their content", roadmap);
    }

    /// <summary>
    /// Metric naming rule: a metric must name its harness and its aggregation. The band
    /// table in the one roadmap's <c>Source</c> column is where a band names the harness
    /// that produced it, so a source that names no harness is a number that cannot be
    /// reproduced — the defect behind the "61 vs 3" health-warning confusion, where a
    /// V4 figure quoted without a harness could not be reconciled (it reproduces as
    /// neither 61 nor 3). The table moved here from the deleted V7 status page; the
    /// question it answers is unchanged.
    /// </summary>
    [Fact]
    public void Band_state_table_names_a_source_for_every_metric()
    {
        var lines = Read("docs/plans/ROADMAP.md")
            .Split('\n')
            .Select(line => line.Trim())
            .ToArray();

        var header = Array.FindIndex(lines, line => line.StartsWith("| Band | Population / seed |"));
        Assert.True(header >= 0, "band-state table header not found in docs/plans/ROADMAP.md");

        var rows = lines
            .Skip(header + 2) // past the header and the |---|---| separator
            .TakeWhile(line => line.StartsWith("|"))
            .ToArray();
        Assert.NotEmpty(rows);

        // A Source must name the harness that produced the metric — a *Tests test class,
        // optionally qualified with the asserting method (e.g. BalanceScenarioTests.AssertTargetBands).
        // A bare count, a commit hash or a prior status page names no harness and cannot be re-run.
        foreach (var row in rows)
        {
            var cells = row.Split('|').Select(cell => cell.Trim()).Where(cell => cell.Length > 0).ToArray();
            Assert.True(cells.Length == 5, $"band row does not have 5 columns: {row}");
            Assert.True(HarnessToken().IsMatch(cells[4]),
                $"band row's Source names no harness (a *Tests class): {row}");
        }

        // The reconciled health-warning row must name both harnesses, not a bare count.
        var healthRow = Assert.Single(rows, row => row.Contains("Health warnings"));
        Assert.Contains("FamilyReleaseScenarioTests", healthRow);
        Assert.Contains("BalanceScenarioTests", healthRow);
    }

    private static Regex HarnessToken() => new(@"[A-Za-z_][A-Za-z0-9_]*Tests\b", RegexOptions.Compiled);
}


[Trait("Category", "Documentation")]
public class CommandCoverageTests
{
    /// <summary>
    /// Every file that may hold an <c>AdminCommand</c> apply case: the engine plus each of its
    /// collaborators. The switch lives in <c>Services/Simulation/</c> now, so <b>this list is part
    /// of the guard and has to grow with the directory</b> — a collaborator that is added and not
    /// named here would hold cases the guard cannot see.
    /// <see cref="Every_collaborator_is_covered_by_the_guard"/> fails on that drift, so the list
    /// cannot silently fall behind the code.
    /// </summary>
    private static readonly string[] AdminCommandSources =
    {
        "Genelife.Application/Services/SimulationEngine.cs",
        "Genelife.Application/Services/WorldSnapshotCapture.cs",
        "Genelife.Application/Services/Simulation/AdminCommandExecutor.cs",
        "Genelife.Application/Services/Simulation/DayTimelineQueries.cs",
        "Genelife.Application/Services/Simulation/EconomyQueries.cs",
        "Genelife.Application/Services/Simulation/FamilyQueries.cs",
        "Genelife.Application/Services/Simulation/GenosSnapshotReadModels.cs",
        "Genelife.Application/Services/Simulation/HousingQueries.cs",
        "Genelife.Application/Services/Simulation/LifecycleQueries.cs",
        "Genelife.Application/Services/Simulation/MapBuildingReaders.cs",
        "Genelife.Application/Services/Simulation/MapTerrainReaders.cs",
        "Genelife.Application/Services/Simulation/PlayerIdentity.cs",
        "Genelife.Application/Services/Simulation/PlayerIntentPipeline.cs",
        "Genelife.Application/Services/Simulation/PlayerQueries.cs",
        "Genelife.Application/Services/Simulation/WorldRestore.cs",
    };

    [Fact]
    public void Every_admin_command_has_an_apply_case()
    {
        var source = string.Concat(AdminCommandSources.Select(Read));
        var cases = Regex.Matches(source, @"case\s+([A-Za-z0-9_]+Command)\s+[a-zA-Z_]")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        var commands = typeof(AdminCommand).Assembly.GetTypes()
            .Where(type => type.IsSubclassOf(typeof(AdminCommand)) && !type.IsAbstract)
            .Select(type => type.Name)
            .OrderBy(name => name)
            .ToArray();

        var missing = commands.Where(command => !cases.Contains(command)).ToArray();
        Assert.Empty(missing);
    }

    /// <summary>
    /// The file list above must name every collaborator on disk: a new file under
    /// <c>Services/Simulation/</c> is a new place an apply case can live, and the guard has to
    /// cover it. Adding a collaborator therefore fails this test until the list is extended.
    /// </summary>
    [Fact]
    public void Every_collaborator_is_covered_by_the_guard()
    {
        var directory = Path.Combine(RepositoryRoot(), "Genelife.Application/Services/Simulation");
        var onDisk = Directory.EnumerateFiles(directory, "*.cs")
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();
        var listed = AdminCommandSources
            .Where(path => path.Contains("Services/Simulation/", StringComparison.Ordinal))
            .Select(Path.GetFileName)
            .OrderBy(name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(onDisk, listed);
    }

    private static string Read(string relativePath) =>
        File.ReadAllText(Path.Combine(RepositoryRoot(), relativePath));

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "GeneLife.sln")))
            directory = directory.Parent;
        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
