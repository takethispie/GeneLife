using System.Reflection;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Genelife.UnitTests.Snapshots;

/// <summary>
/// Generalises <see cref="DtoGuard"/>'s mechanic from the snapshot DTOs to the Marten read
/// models. A read model is a plain document type whose fields are written by producers: the
/// Marten projections under <c>Genelife.Infrastructure/Projections</c> and the live-world save
/// producer (<c>WorldSaveService.Build</c>). A field a producer stops writing is never updated,
/// so the page or API response silently serves a stale value — the read-model twin of the
/// <c>CompaniesEqual</c> omission. The guard reflects over the document's shape generically
/// (via <see cref="DtoGuard"/>) and fails naming any field no producer writes, instead of
/// trusting a hand-maintained list. A field of a value type the probe does not know throws
/// rather than passing.
/// </summary>
internal static class ProjectionGuard
{
    private const string ProjectionsDirectory = "Genelife.Infrastructure/Projections";
    private const string SaveProducerFile = "Genelife.Infrastructure/Services/WorldSaveService.cs";

    /// <summary>Repository root, located by walking up to the solution file.</summary>
    public static string RepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "GeneLife.sln")))
            directory = directory.Parent;

        return directory?.FullName
            ?? throw new InvalidOperationException("Repository root not found while probing the read models.");
    }

    /// <summary>
    /// Read-model property names assigned by the projection class <paramref name="className"/>.
    /// A projection is a class of handlers, so every declaration is scanned; a class that cannot
    /// be found throws rather than silently covering nothing. Pass <paramref name="sourceOverride"/>
    /// to probe arbitrary source text (used by the producer-side negative control).
    /// </summary>
    public static IReadOnlySet<string> FieldsWrittenByProjectionClass(string className, string? sourceOverride = null)
    {
        var declarations = new List<SyntaxNode>();

        if (sourceOverride is not null)
        {
            declarations.AddRange(Declarations(Parse(sourceOverride), className));
        }
        else
        {
            foreach (var file in Directory.GetFiles(Path.Combine(RepositoryRoot(), ProjectionsDirectory), "*.cs"))
                declarations.AddRange(Declarations(Parse(File.ReadAllText(file)), className));
        }

        if (declarations.Count == 0)
            throw new InvalidOperationException(
                $"Projection class '{className}' was not found under {ProjectionsDirectory}. A renamed or deleted projection leaves its read model unguarded.");

        return AssignedNames(declarations);
    }

    /// <summary>
    /// Read-model property names assigned by <c>WorldSaveService</c>, the producer that writes
    /// the read model from the live world (as opposed to replaying events).
    ///
    /// The whole file is scanned, not just <c>Build</c>: the batch is built by the class'
    /// incremental builder (<c>BatchBuilder.AddGenos</c>/<c>Complete</c>), which the periodic
    /// save feeds a slice at a time, and <c>Build</c> is a thin one-pass wrapper over it. A
    /// guard that only looked inside <c>Build</c> would report every field as unwritten and
    /// pass a producer that writes nothing.
    /// </summary>
    public static IReadOnlySet<string> FieldsWrittenBySaveProducer()
    {
        var root = Parse(File.ReadAllText(Path.Combine(RepositoryRoot(), SaveProducerFile))).GetRoot();
        var methods = root.DescendantNodes().OfType<MethodDeclarationSyntax>().ToList();

        if (!methods.Any(method => method.Identifier.Text == "Build"))
            throw new InvalidOperationException("WorldSaveService.Build was not found; the live read-model producer has moved.");

        return AssignedNames(methods);
    }

    /// <summary>
    /// Names of every public property of <paramref name="readModel"/> that none of the supplied
    /// producers writes, ordinal-sorted. Properties are enumerated from the type, so a dropped
    /// write shows up here without anyone maintaining the list; a property of an unrecognised
    /// value type throws (see <see cref="DtoGuard.EnsureProbeable"/>).
    /// </summary>
    public static IReadOnlyList<string> UncoveredFields(Type readModel, params IReadOnlySet<string>[] producers)
    {
        var written = producers.SelectMany(producer => producer).ToHashSet(StringComparer.Ordinal);
        var missing = new List<string>();

        foreach (var property in readModel.GetProperties(BindingFlags.Public | BindingFlags.Instance))
        {
            DtoGuard.EnsureProbeable(property.PropertyType);
            if (!written.Contains(property.Name))
                missing.Add(property.Name);
        }

        return missing.OrderBy(name => name, StringComparer.Ordinal).ToList();
    }

    private static SyntaxTree Parse(string source) => CSharpSyntaxTree.ParseText(source);

    private static IEnumerable<TypeDeclarationSyntax> Declarations(SyntaxTree tree, string className) =>
        tree.GetRoot().DescendantNodes().OfType<TypeDeclarationSyntax>()
            .Where(type => type.Identifier.Text == className);

    /// <summary>
    /// Property names a set of handlers writes. Covers the shapes a projection or save producer
    /// uses: <c>doc.Field = …</c> and compound assignments, <c>new Doc { Field = … }</c> object
    /// initialisers, <c>doc.Field++</c>, and <c>doc.Collection.Add/Remove(…)</c>. Locals are not
    /// collected, so a name here is always a property write.
    /// </summary>
    private static IReadOnlySet<string> AssignedNames(IEnumerable<SyntaxNode> scopes)
    {
        var names = new HashSet<string>(StringComparer.Ordinal);

        foreach (var node in scopes.SelectMany(scope => scope.DescendantNodesAndSelf()))
        {
            switch (node)
            {
                case AssignmentExpressionSyntax { Left: MemberAccessExpressionSyntax member }:
                    names.Add(member.Name.Identifier.Text);
                    break;

                // `new Doc { Field = … }` — the assignment's left is a bare identifier whose
                // parent is the object initialiser, never a local.
                case AssignmentExpressionSyntax { Left: IdentifierNameSyntax identifier } assignment
                    when assignment.Parent is InitializerExpressionSyntax:
                    names.Add(identifier.Identifier.Text);
                    break;

                case PostfixUnaryExpressionSyntax { Operand: MemberAccessExpressionSyntax postfix }:
                    names.Add(postfix.Name.Identifier.Text);
                    break;

                case PrefixUnaryExpressionSyntax { Operand: MemberAccessExpressionSyntax prefix }:
                    names.Add(prefix.Name.Identifier.Text);
                    break;

                // `doc.ParentIds.Add(x)` mutates the collection property like an assignment would.
                case InvocationExpressionSyntax
                {
                    Expression: MemberAccessExpressionSyntax { Expression: MemberAccessExpressionSyntax receiver } call
                } when call.Name.Identifier.Text is "Add" or "Remove":
                    names.Add(receiver.Name.Identifier.Text);
                    break;
            }
        }

        return names;
    }
}
