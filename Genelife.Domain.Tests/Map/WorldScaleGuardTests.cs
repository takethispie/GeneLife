using Genelife.Api.DTOs;
using Genelife.Map;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Genelife.UnitTests.Map;

/// <summary>
/// A test that creates a population must not run the simulation so densely that the tick
/// leaves its budget, or it is not testing the product.
///
/// <para>
/// The failure mode is concrete and measured: a populated-world integration test created
/// 5000 genoses in a 256x256 extent — a few thousand times the product's density, since the
/// product runs <see cref="WorldPopulation.Default"/> across <see cref="MapOptions.Default"/>
/// — and then ticked it. Under suite load those ticks overran the 50ms budget
/// by 12,529-28,471ms and dominated the run (571s for 111 tests).
/// </para>
///
/// <para>
/// Small extents stay legitimate for tests about extent handling or with no/tiny
/// populations, so this guard only fires on a LARGE population on a non-product extent
/// (a fifth of the product population, <see cref="LargePopulation"/>). The accepted fixture is
/// the PO ruling's 256x256 (keep the geometry, change the population) at a tenth of the
/// product population, so it scales with the default instead of pinning the number that
/// fitted an older one. It reads the test sources with Roslyn
/// rather than a hand-maintained list, so a future <c>new CreateMapRequest(seed, 256, 256, 5000, …)</c>
/// fails here instead of silently re-introducing the density cliff.
/// </para>
///
/// <para>
/// Every number is derived from the product's own defaults (<see cref="WorldPopulation.Default"/>
/// and <see cref="MapOptions.Default"/>) — there is no hardcoded extent/population pair to drift. A
/// creation that names the product constants (<c>MapOptions.Default.Width</c>) cannot drift and
/// is not flagged.
/// </para>
/// </summary>
[Trait("Category", "Documentation")]
public sealed class WorldScaleGuardTests
{
    /// <summary>
    /// A population this large on anything but the product extent is the density cliff this
    /// guard exists to prevent. Below it a small extent is a legitimate fixture (placement,
    /// extent handling, rect queries), so it is deliberately not policed. Derived from the
    /// product population, never written as a literal.
    /// </summary>
    internal const int LargePopulation = WorldPopulation.Default / 5; // 1000 today

    /// <summary>
    /// The density the product actually runs: <see cref="WorldPopulation.Default"/> genoses
    /// spread over <see cref="MapOptions.Default"/> today.
    /// </summary>
    internal static double ProductDensity =>
        (double)WorldPopulation.Default / ((long)MapOptions.Default.Width * MapOptions.Default.Height);

    private static readonly string[] TestProjects =
    [
        "Genelife.Api.IntegrationTests",
        "Genelife.Domain.Tests",
        "Genelife.Performance.Tests"
    ];

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void Populated_worlds_are_created_at_the_product_density_not_a_cramped_one()
    {
        var offenders = new List<string>();
        var unverifiable = new List<string>();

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
                var name = Path.GetFileName(file);

                foreach (var creation in root.DescendantNodes().OfType<ObjectCreationExpressionSyntax>())
                {
                    if (creation.Type?.ToString() is not ("CreateMapRequest" or "Genelife.Api.DTOs.CreateMapRequest"))
                        continue;

                    var arguments = creation.ArgumentList?.Arguments;
                    if (arguments is null || arguments.Value.Count < 4)
                        continue;

                    // Positional shape: (seed, width, height, population, …).
                    Check(offenders, unverifiable, name, creation.GetLocation(),
                        Int(arguments.Value[1].Expression),
                        Int(arguments.Value[2].Expression),
                        Int(arguments.Value[3].Expression));
                }

                // Named-argument shape used by the shared world-creation helpers.
                foreach (var call in root.DescendantNodes().OfType<InvocationExpressionSyntax>())
                {
                    if (call.Expression is not IdentifierNameSyntax { Identifier.Text: "CreateWorldAsync" })
                        continue;

                    Check(offenders, unverifiable, name, call.GetLocation(),
                        NamedInt(call, "width"),
                        NamedInt(call, "height"),
                        NamedInt(call, "population"));
                }
            }
        }

        // A creation whose size/population is a variable cannot be judged from the source. It is
        // reported rather than guessed at, so a helper that hides a dense world is visible in the
        // run output instead of looking checked. It is not a failure: the shared helpers legitimately
        // take their extent from the caller.
        if (unverifiable.Count > 0)
        {
            Console.WriteLine(
                $"WorldScaleGuard: {unverifiable.Count} world creation site(s) take a non-literal size or " +
                "population and were NOT checked statically:\n" + string.Join("\n", unverifiable));
        }

        Assert.True(offenders.Count == 0,
            "a populated world was created below the product's density — a large population on a small " +
            "extent is a configuration the product never runs. Create it at MapOptions.Default:\n  " +
            string.Join("\n  ", offenders));
    }

    /// <summary>
    /// The guard's rule on its own, for tests: returns null when a world at this extent and
    /// population is acceptable, otherwise a description of how far above the product density it is.
    /// </summary>
    internal static string? Describe(int width, int height, int population)
    {
        // A tiny fixture is legitimate; an over-maximum count is a rejection test that never runs.
        if (population < LargePopulation || population > WorldPopulation.Maximum)
            return null;

        var area = (long)width * height;
        if (area <= 0)
            return $"{width}x{height} is not a usable extent";

        var density = (double)population / area;
        if (density <= ProductDensity)
            return null;

        return $"{width}x{height} population {population} is {density / ProductDensity:F0}x the product " +
               $"density ({WorldPopulation.Default} across {MapOptions.Default.Width}x{MapOptions.Default.Height})";
    }

    private static void Check(
        List<string> offenders,
        List<string> unverifiable,
        string file,
        Location location,
        int? width,
        int? height,
        int? population)
    {
        // A null means the argument is not an integer literal (it names a constant, a variable
        // or a parameter), so the source alone cannot say what world this creates.
        if (width is null || height is null || population is null)
        {
            var line = location.GetLineSpan().StartLinePosition.Line + 1;
            unverifiable.Add($"{file}:{line} ({width?.ToString() ?? "?"}x{height?.ToString() ?? "?"} " +
                             $"population {population?.ToString() ?? "?"})");
            return;
        }

        var verdict = Describe(width.Value, height.Value, population.Value);
        if (verdict is not null)
            offenders.Add($"{file}: {verdict}");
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