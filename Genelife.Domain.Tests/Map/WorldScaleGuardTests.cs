using Genelife.Api.DTOs;
using Genelife.Map;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Genelife.UnitTests.Map;

/// <summary>
/// A test that creates a population must not run the simulation so densely that the tick
/// leaves its budget, or it is not testing the product (t_2b3900e0).
///
/// <para>
/// The failure mode is concrete and measured: a populated-world integration test created
/// 5000 genoses in a 256x256 extent — ~15,600x the product's density, since the product runs
/// <see cref="WorldPopulation.Default"/> across <see cref="MapOptions.Default"/> =
/// 32000x32000 — and then ticked it. Under suite load those ticks overran the 50ms budget
/// by 12,529-28,471ms and dominated the run (571s for 111 tests).
/// </para>
///
/// <para>
/// Small extents stay legitimate for tests about extent handling or with no/tiny
/// populations, so this guard only fires on a LARGE population on a non-product extent
/// (a fifth of the product population). The accepted fixture is the PO ruling's 256x256
/// with 500 genoses (t_2b3900e0: keep the geometry, change the population) — 10x less
/// dense than the 5000 that caused the cliff. It reads the test sources with Roslyn rather
/// than a hand-maintained list, so a future <c>new CreateMapRequest(seed, 256, 256, 5000, …)</c>
/// fails here instead of silently re-introducing the density cliff. A creation that names
/// the product constants (<c>MapOptions.Default.Width</c>) cannot drift and is not flagged.
/// </para>
/// </summary>
[Trait("Category", "Documentation")]
public sealed class WorldScaleGuardTests
{
    /// <summary>
    /// A population this large on anything but the product extent is the density cliff this
    /// guard exists to prevent. Below it a small extent is a legitimate fixture (placement,
    /// extent handling, rect queries), so it is deliberately not policed.
    /// </summary>
    private const int LargePopulation = WorldPopulation.Default / 5; // 1000

    private static readonly string[] TestProjects =
    [
        "Genelife.Api.IntegrationTests",
        "Genelife.Domain.Tests",
        "Genelife.Performance.Tests"
    ];

    [Fact]
    public void Populated_worlds_are_created_at_the_product_density_not_a_cramped_one()
    {
        var realDensity = (double)WorldPopulation.Default / ((long)MapOptions.Default.Width * MapOptions.Default.Height);
        var offenders = new List<string>();

        foreach (var project in TestProjects)
        {
            var directory = Path.Combine(RepositoryRoot(), project);
            if (!Directory.Exists(directory))
                continue;

            foreach (var file in Directory.GetFiles(directory, "*.cs", SearchOption.AllDirectories))
            {
                var separator = Path.DirectorySeparatorChar;
                if (file.Contains($"{separator}bin{separator}") || file.Contains($"{separator}obj{separator}"))
                    continue;

                var root = CSharpSyntaxTree.ParseText(File.ReadAllText(file)).GetRoot();

                foreach (var creation in root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
                {
                    if (creation.Type?.ToString() is not ("CreateMapRequest" or "Genelife.Api.DTOs.CreateMapRequest"))
                        continue;

                    var arguments = creation.ArgumentList?.Arguments;
                    if (arguments is null || arguments.Value.Count < 4)
                        continue;

                    // Positional shape: (seed, width, height, population, …).
                    Check(offenders, file, realDensity,
                        Int(arguments.Value[1].Expression),
                        Int(arguments.Value[2].Expression),
                        Int(arguments.Value[3].Expression));
                }

                // Named-argument shape used by the shared world-creation helpers.
                foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (call.Expression is not IdentifierNameSyntax { Identifier.Text: "CreateWorldAsync" })
                        continue;

                    Check(offenders, file, realDensity,
                        NamedInt(call, "width"),
                        NamedInt(call, "height"),
                        NamedInt(call, "population"));
                }
            }
        }

        Assert.True(offenders.Count == 0,
            "a populated world was created below the product's density — a large population on a small " +
            "extent is a configuration the product never runs (t_2b3900e0). Create it at MapOptions.Default:\n  " +
            string.Join("\n  ", offenders));
    }

    private static void Check(List<string> offenders, string file, double realDensity, int? width, int? height, int? population)
    {
        // A null means the argument names the product constants (e.g. MapOptions.Default.Width),
        // which cannot drift from the product — nothing to check.
        if (width is null || height is null || population is null)
            return;

        // A tiny fixture is legitimate; an over-maximum count is a rejection test that never runs.
        if (population < LargePopulation || population > WorldPopulation.Maximum)
            return;

        var density = (double)population.Value / ((long)width.Value * height.Value);
        if (density <= realDensity)
            return;

        offenders.Add(
            $"{Path.GetFileName(file)}: {width}x{height} population {population} is {density / realDensity:F0}x the real density");
    }

    private static int? Int(ExpressionSyntax expression) =>
        expression is LiteralExpressionSyntax { Token.Value: int value } ? value : null;

    private static int? NamedInt(InvocationExpressionSyntax call, string name)
    {
        foreach (var argument in call.ArgumentList.Arguments)
        {
            if (argument.NameColon?.Name.Identifier.Text == name)
                return Int(argument.Expression);
        }

        return null;
    }

    private static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "GeneLife.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Repository root not found.");
    }
}
