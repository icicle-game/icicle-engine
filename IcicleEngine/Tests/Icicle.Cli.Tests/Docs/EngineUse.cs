using Icicle.Host.Native;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace Icicle.Cli.Tests.Docs;

/// <summary>What the Templates and Examples name of the engine: these are the types and members an author meets first.</summary>
internal static class EngineUse
{
    /// <summary>Every engine type and member they name, by its documentation id, with the Projects that name it.</summary>
    public static IReadOnlyDictionary<string, SortedSet<string>> Collect(string engineRoot)
    {
        var use = new Dictionary<string, SortedSet<string>>(StringComparer.Ordinal);
        var projects = new[] { "Templates", "Examples" }.SelectMany(top => Directory.GetDirectories(Path.Combine(engineRoot, top))).Where(static dir => File.Exists(Path.Combine(dir, "Src", "Game.cs")));
        foreach (var (name, symbols) in projects.AsParallel().Select(static dir => (Path.GetFileName(dir), Symbols(dir).ToArray())).ToArray())
            foreach (var symbol in symbols)
            {
                if (!use.TryGetValue(symbol, out var by)) use[symbol] = by = new SortedSet<string>(StringComparer.Ordinal);
                by.Add(name);
            }
        return use;
    }

    private static IEnumerable<string> Symbols(string project)
    {
        var code = Path.Combine(project, "Src");
        var game = RoslynGameLoader.Compile(new GameSource(code, Path.Combine(code, "Game.cs"), project), "Game")[^1];
        Assert.Empty(game.GetDiagnostics().Where(static d => d.Severity == DiagnosticSeverity.Error));
        foreach (var tree in game.SyntaxTrees.Where(tree => tree.FilePath.StartsWith(code, StringComparison.Ordinal)))
        {
            var model = game.GetSemanticModel(tree);
            foreach (var node in tree.GetRoot().DescendantNodes().Where(static node => node is SimpleNameSyntax or BaseObjectCreationExpressionSyntax or InitializerExpressionSyntax or TypeOfExpressionSyntax))
            {
                var symbol = model.GetSymbolInfo(node).Symbol;
                if (symbol is null or INamespaceSymbol or ILocalSymbol or IParameterSymbol or ITypeParameterSymbol) continue;
                symbol = (symbol is IMethodSymbol { ReducedFrom: { } extension } ? extension : symbol).OriginalDefinition;
                // A value of an enum is told by its type, and so is a constructor.
                if (symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } or IFieldSymbol { ContainingType.TypeKind: TypeKind.Enum }) symbol = symbol.ContainingType;
                if (symbol.ContainingAssembly?.Name.StartsWith("Icicle.", StringComparison.Ordinal) != true) continue;
                yield return symbol.GetDocumentationCommentId()!;
                if (symbol.ContainingType is { } type) yield return type.GetDocumentationCommentId()!;
            }
        }
    }
}
