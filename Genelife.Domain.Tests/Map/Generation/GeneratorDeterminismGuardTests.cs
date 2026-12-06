using System.Text;

namespace Genelife.UnitTests.Map.Generation;

/// <summary>
/// A source-level guard: the generator must not reach for a randomness or hash
/// primitive whose result is not stable across processes, runtimes or machines.
///
/// <para>
/// <c>System.Random</c> is documented not to keep its sequence across .NET
/// versions; <c>string.GetHashCode()</c> is randomised per process; every
/// <c>GetHashCode</c> implementation is an implementation detail; and
/// <c>Guid.NewGuid</c>/<c>DateTime.Now</c> are ambient state. Any of them in the
/// generator makes "same seed ⇒ same world" false in a way no golden test can
/// catch until it has already happened on a different machine — which is why
/// this is a guard test over the source rather than a runtime assertion.
/// </para>
///
/// <para>
/// The scan covers <c>Genelife.Domain/Map</c> recursively, comments and string
/// literals stripped (naming a banned type in a comment is how you document the
/// ban). Add new generator code under that folder and it is covered automatically.
/// </para>
/// </summary>
public class GeneratorDeterminismGuardTests
{
    private static readonly string[] ForbiddenTokens =
    [
        "new Random(",
        "Random.Shared",
        "System.Random",
        "GetHashCode",
        "Guid.NewGuid",
        "DateTime.Now",
        "DateTime.UtcNow",
        "Environment.TickCount"
    ];

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_generator_has_no_unstable_randomness_or_hashing_reachable()
    {
        var root = FindRepositoryRoot();
        var generatorDirectory = Path.Combine(root, "Genelife.Domain", "Map");

        Assert.True(Directory.Exists(generatorDirectory), $"Generator source not found at {generatorDirectory}.");

        var offenders = new List<string>();
        var scanned = 0;

        foreach (var file in Directory.EnumerateFiles(generatorDirectory, "*.cs", SearchOption.AllDirectories))
        {
            scanned++;
            var relative = Path.GetRelativePath(root, file);
            var code = StripCommentsAndLiterals(File.ReadAllText(file));

            foreach (var token in ForbiddenTokens)
            {
                if (code.Contains(token, StringComparison.Ordinal))
                    offenders.Add($"{relative}: {token}");
            }
        }

        Assert.True(scanned > 0, "The guard scanned no generator source — the path is wrong, so the guard proves nothing.");
        Assert.True(
            offenders.Count == 0,
            "The generator must use the pinned PRNG (SplitMix64/xoshiro256** in Genelife.Map.Generation.WorldRandom). " +
            "Found unstable sources: " + string.Join("; ", offenders));
    }

    [Fact(Timeout = TestTimeouts.FastLoop)]
    public void The_guard_actually_catches_a_banned_token()
    {
        // A guard that cannot fail is not a guard. This is the same scanner over
        // a synthetic snippet, and it must report the token.
        var stripped = StripCommentsAndLiterals(
            "var r = new Random(1); // new Random(2)\nvar s = \"new Random(3)\";\n/* new Random(4) */");

        Assert.Contains("new Random(", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("new Random(2)", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("new Random(3)", stripped, StringComparison.Ordinal);
        Assert.DoesNotContain("new Random(4)", stripped, StringComparison.Ordinal);
    }

    /// <summary>
    /// Finds the repository root from the test binaries (bin/&lt;config&gt;/&lt;tfm&gt;)
    /// by walking up to <c>GeneLife.sln</c>. The tests run from a build output
    /// directory, so a relative path would silently scan the wrong place.
    /// </summary>
    private static string FindRepositoryRoot()
    {
        for (var directory = new DirectoryInfo(AppContext.BaseDirectory); directory is not null; directory = directory.Parent)
        {
            if (File.Exists(Path.Combine(directory.FullName, "GeneLife.sln")))
                return directory.FullName;
        }

        throw new DirectoryNotFoundException(
            $"No GeneLife.sln above {AppContext.BaseDirectory}; cannot locate the generator source.");
    }

    /// <summary>
    /// Removes <c>//</c> and <c>/* */</c> comments, then string/char literals, so
    /// a banned name in documentation or a message does not trip the guard while
    /// a banned name in code does.
    /// </summary>
    private static string StripCommentsAndLiterals(string source)
    {
        var output = new StringBuilder(source.Length);

        for (var i = 0; i < source.Length; i++)
        {
            var c = source[i];
            var next = i + 1 < source.Length ? source[i + 1] : '\0';

            if (c == '/' && next == '/')
            {
                while (i < source.Length && source[i] != '\n')
                    i++;
                output.Append('\n');
                continue;
            }

            if (c == '/' && next == '*')
            {
                i += 2;
                while (i + 1 < source.Length && !(source[i] == '*' && source[i + 1] == '/'))
                    i++;
                i++;
                output.Append(' ');
                continue;
            }

            if (c == '\'')
            {
                i++;
                while (i < source.Length && source[i] != '\'')
                {
                    if (source[i] == '\\')
                        i++;
                    i++;
                }

                output.Append('\'');
                continue;
            }

            if (c == '"')
            {
                i++;
                while (i < source.Length && source[i] != '"')
                {
                    if (source[i] == '\\')
                        i++;
                    i++;
                }

                output.Append("\"\"");
                continue;
            }

            output.Append(c);
        }

        return output.ToString();
    }
}