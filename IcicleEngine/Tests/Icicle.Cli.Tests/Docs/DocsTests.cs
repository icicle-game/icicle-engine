using Microsoft.CodeAnalysis;

namespace Icicle.Cli.Tests.Docs;

/// <summary>The documents say what the engine does: what can be written by a program is, and what is written by hand is checked.</summary>
public sealed class DocsTests
{
    private static readonly string EngineRoot = Publish.FindRepoRoot(AppContext.BaseDirectory)!;
    private static readonly string Reference = Path.Combine(EngineRoot, "..", "docs", "reference");

    private static readonly Lazy<IReadOnlyDictionary<string, SortedSet<string>>> Use = new(static () => EngineUse.Collect(EngineRoot));

    public static TheoryData<string> Modules => new(ApiReference.Modules);

    /// <summary>What an author copies from has to be explained: every engine type and member a Template or an Example names has a summary.</summary>
    [Fact]
    public void WhatTheTemplatesAndExamplesNameIsExplained()
    {
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var module in Directory.GetDirectories(Path.Combine(EngineRoot, "Src")).Select(static dir => Path.GetFileName(dir)))
        {
            var compilation = ApiReference.Compile(EngineRoot, module);
            foreach (var id in Use.Value.Keys)
                // What a generator adds is not in the sources, and says for itself what it is.
                if (DocumentationCommentId.GetFirstSymbolForDeclarationId(id, compilation) is { } symbol && SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilation.Assembly) && ApiReference.Summary(symbol) is null)
                    missing.Add($"{module} {id} ({string.Join(", ", Use.Value[id].Take(3))})");
        }
        Assert.True(missing.Count == 0, $"{missing.Count} of {Use.Value.Count} have no summary:\n{string.Join('\n', missing)}");
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void TheApiPageOfAModuleIsUpToDate(string module) =>
        IsUpToDate(Path.Combine("api", $"{module}.md"), ApiReference.Page(EngineRoot, module, Use.Value));

    private static void IsUpToDate(string page, string expected)
    {
        var path = Path.Combine(Reference, page);
        if (Environment.GetEnvironmentVariable("ICICLE_UPDATE_DOCS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, expected);
        }
        var actual = File.Exists(path) ? File.ReadAllText(path).ReplaceLineEndings("\n") : "";
        Assert.True(actual == expected, $"docs/reference/{page.Replace('\\', '/')} is out of date. Write it again with: ICICLE_UPDATE_DOCS=1 dotnet test IcicleEngine/Tests/Icicle.Cli.Tests --filter Docs");
    }
}
