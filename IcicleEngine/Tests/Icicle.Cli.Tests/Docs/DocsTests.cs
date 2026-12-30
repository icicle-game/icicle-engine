using Microsoft.CodeAnalysis;

namespace Icicle.Cli.Tests.Docs;

/// <summary>The documents say what the engine does: what can be written by a program is, and what is written by hand is checked.</summary>
public sealed class DocsTests
{
    private static readonly string EngineRoot = Publish.FindRepoRoot(AppContext.BaseDirectory)!;
    private static readonly string Repository = Path.GetFullPath(Path.Combine(EngineRoot, ".."));
    private static readonly string Reference = Path.Combine(Repository, "docs", "reference");
    private const string Update = "ICICLE_UPDATE_DOCS=1 dotnet test IcicleEngine/Tests/Icicle.Cli.Tests --filter Docs";

    private static readonly Lazy<IReadOnlyDictionary<string, SortedSet<string>>> Use = new(static () => EngineUse.Collect(EngineRoot));

    public static TheoryData<string> Modules => new(ApiReference.Modules);

    /// <summary>What an author copies from has to be explained: every type and member of the manual that a Template or an Example names has a summary.</summary>
    [Fact]
    public void WhatTheTemplatesAndExamplesNameIsExplained()
    {
        var missing = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var module in ApiReference.Modules)
        {
            var compilation = ApiReference.Compile(EngineRoot, module);
            foreach (var id in Use.Value.Keys)
                // What a generator adds is not in the sources, and says for itself what it is.
                if (DocumentationCommentId.GetFirstSymbolForDeclarationId(id, compilation) is { } symbol && SymbolEqualityComparer.Default.Equals(symbol.ContainingAssembly, compilation.Assembly) && ApiReference.Summary(symbol, compilation) is null)
                    missing.Add($"{module} {id} ({string.Join(", ", Use.Value[id].Take(3))})");
        }
        Assert.True(missing.Count == 0, $"{missing.Count} of {Use.Value.Count} have no summary:\n{string.Join('\n', missing)}");
    }

    [Theory]
    [MemberData(nameof(Modules))]
    public void TheApiPageOfAModuleIsUpToDate(string module) =>
        IsUpToDate(Path.Combine("api", $"{module}.md"), ApiReference.Page(EngineRoot, module, Use.Value));

    [Theory]
    [InlineData("components")]
    [InlineData("resources-and-messages")]
    [InlineData("systems")]
    [InlineData("methods")]
    [InlineData("console")]
    [InlineData("settings")]
    [InlineData("cli")]
    public async Task AReferencePageIsUpToDate(string page) => IsUpToDate($"{page}.md", page switch
    {
        "components" => new EngineReference().Components(),
        "resources-and-messages" => new EngineReference().ResourcesAndMessages(),
        "systems" => new EngineReference().Systems(),
        "methods" => new EngineReference().Methods(),
        "console" => new EngineReference().Console(),
        "settings" => EngineReference.Settings(),
        _ => await EngineReference.CommandsAsync(),
    });

    public static TheoryData<string> Written => new(WrittenPages.Of(Repository));

    [Theory]
    [MemberData(nameof(Written))]
    public async Task APageShowsCodeCommandsAndLinksThatExist(string page)
    {
        var path = Path.Combine(Repository, page);
        var text = File.ReadAllText(path).ReplaceLineEndings("\n");
        var expected = WrittenPages.WithCode(text, EngineRoot);
        if (expected != text && Environment.GetEnvironmentVariable("ICICLE_UPDATE_DOCS") == "1") File.WriteAllText(path, text = expected);
        Assert.True(expected == text, $"{page} shows code that is not what runs. Write it again with: {Update}");

        string[] wrong = [.. WrittenPages.BrokenFragments(text), .. WrittenPages.BrokenLinks(Repository, page), .. await WrittenPages.UnknownCommandsAsync(text)];
        Assert.True(wrong.Length == 0, $"{page}:\n{string.Join('\n', wrong)}");
    }

    private static void IsUpToDate(string page, string expected)
    {
        var path = Path.Combine(Reference, page);
        if (Environment.GetEnvironmentVariable("ICICLE_UPDATE_DOCS") == "1")
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, expected);
        }
        var actual = File.Exists(path) ? File.ReadAllText(path).ReplaceLineEndings("\n") : "";
        Assert.True(actual == expected, $"docs/reference/{page.Replace('\\', '/')} is out of date. Write it again with: {Update}");
    }
}
