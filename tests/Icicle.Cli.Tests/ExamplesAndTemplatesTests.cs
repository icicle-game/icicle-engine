using Icicle.Host.Native;

namespace Icicle.Cli.Tests;

public sealed class ExamplesAndTemplatesTests
{
    public static TheoryData<string, string?> AllProjects => new()
    {
        { "templates/Template2D", "ky63xbsjc3" },
        { "templates/Template3D", "ky63xbsjc3" },
        { "examples/Crowd", "p6tp7nj4rd" },
        { "examples/Hello", null },
        { "examples/Orrery", "evp6skhhw0" },
        { "examples/Particles", "bdw6bbt0c9" },
        { "examples/PhysicsPile", "rx3ejv012v" },
        { "examples/RealtimeGi", "t6tzh71bc7" },
        { "examples/Showcase", "w1a4hyxtyj" },
        { "examples/Swarm", "st7v2ewyhr" },
        { "examples/UiUpscale", "zrjyjqbm9p" },
        { "examples/VirtualGeometry", "e832kyftpd" },
    };

    private static string RepoRoot()
    {
        var root = Publish.FindRepoRoot(AppContext.BaseDirectory);
        Assert.NotNull(root);
        return root;
    }

    [Theory]
    [MemberData(nameof(AllProjects))]
    public async Task ProjectIdsCheckPassesAndPreservesGameAssetId(string relativeDir, string? expectedGameId)
    {
        var projectDir = Path.Combine(RepoRoot(), relativeDir);
        Assert.True(Directory.Exists(projectDir), $"Missing project directory: {relativeDir}");
        Assert.True(File.Exists(Path.Combine(projectDir, "project.icicle")), $"Missing project.icicle: {relativeDir}");

        var gameCs = Path.Combine(projectDir, "src", "Game.cs");
        var gameUid = Path.Combine(projectDir, "src", "Game.cs.uid");
        Assert.True(File.Exists(gameCs), $"Missing src/Game.cs: {relativeDir}");
        Assert.True(File.Exists(gameUid), $"Missing src/Game.cs.uid: {relativeDir}");
        Assert.False(File.Exists(Path.Combine(projectDir, "src", "game.ts")), $"Legacy src/game.ts remains in {relativeDir}");
        Assert.False(File.Exists(Path.Combine(projectDir, "src", "main.ts")), $"Legacy src/main.ts remains in {relativeDir}");
        Assert.False(File.Exists(Path.Combine(projectDir, "src", "main.ts.uid")), $"Legacy src/main.ts.uid remains in {relativeDir}");

        if (expectedGameId is not null)
        {
            var uidText = await File.ReadAllTextAsync(gameUid);
            Assert.Contains($"id = \"{expectedGameId}\"", uidText, StringComparison.Ordinal);
        }

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await CliApp.RunAsync(["ids", projectDir, "--check"], new CliIo(stdout, stderr));
        Assert.True(code == 0, $"ids --check failed for {relativeDir} (exit {code}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");
    }

    [Theory]
    [MemberData(nameof(AllProjects))]
    public void RoslynGameLoaderCompilesAndLoadsPlugin(string relativeDir, string? _)
    {
        var projectDir = Path.Combine(RepoRoot(), relativeDir);
        var codeDir = Path.Combine(projectDir, "src");
        var entry = Path.Combine(codeDir, "Game.cs");

        using var revision = RoslynGameLoader.Load(codeDir, entry);
        Assert.NotNull(revision.Plugin);
        Assert.False(string.IsNullOrWhiteSpace(revision.Plugin.Name));
    }

    [Theory]
    [MemberData(nameof(AllProjects))]
    public void PublishDiscoversStaticGameEntryExpression(string relativeDir, string? _)
    {
        var projectDir = Path.Combine(RepoRoot(), relativeDir);
        var codeDir = Path.Combine(projectDir, "src");
        var entry = Path.Combine(codeDir, "Game.cs");
        var sources = Publish.CollectCSharpSources(codeDir);

        Assert.Contains(entry, sources, StringComparer.Ordinal);
        var expr = Publish.DiscoverGameEntryExpression(sources, entry);
        Assert.Equal("global::Game.CreatePlugin()", expr);
    }

    [Theory]
    [MemberData(nameof(AllProjects))]
    public async Task CliSchemaBuildsAppWithoutGpu(string relativeDir, string? _)
    {
        var projectDir = Path.Combine(RepoRoot(), relativeDir);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await CliApp.RunAsync(["schema", projectDir], new CliIo(stdout, stderr));
        Assert.True(code == 0, $"schema failed for {relativeDir} (exit {code}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");
        Assert.Contains("\"registry\":", stdout.ToString(), StringComparison.Ordinal);
    }
}
