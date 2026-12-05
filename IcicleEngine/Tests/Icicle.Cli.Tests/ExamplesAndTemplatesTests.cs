using Icicle.Host.Native;

namespace Icicle.Cli.Tests;

public sealed class ExamplesAndTemplatesTests
{
    public static TheoryData<string, string?> AllProjects => new()
    {
        { "Templates/Template2D", "ky63xbsjc3" },
        { "Templates/Template3D", "ky63xbsjc3" },
        { "Examples/Crowd", "p6tp7nj4rd" },
        { "Examples/Hello", null },
        { "Examples/Orrery", "evp6skhhw0" },
        { "Examples/Particles", "bdw6bbt0c9" },
        { "Examples/PhysicsPile", "rx3ejv012v" },
        { "Examples/RealtimeGi", "t6tzh71bc7" },
        { "Examples/Showcase", "w1a4hyxtyj" },
        { "Examples/Swarm", "st7v2ewyhr" },
        { "Examples/UiUpscale", "zrjyjqbm9p" },
        { "Examples/VirtualGeometry", "e832kyftpd" },
        { "Examples/StressEcsGeometry", "z6b4gw1pqd" },
        { "Examples/StressParticles", "rfabggqb87" },
        { "Examples/StressPhysics", "hpedsjpn6a" },
        { "Examples/StressSprites", "wqvat7r4jj" },
        { "Examples/StressGiLighting", "e865r7bdae" },
        { "Examples/StressUiAnimation", "m6w71afd0m" },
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

        var gameCs = Path.Combine(projectDir, "Src", "Game.cs");
        var gameUid = Path.Combine(projectDir, "Src", "Game.cs.uid");
        Assert.True(File.Exists(gameCs), $"Missing Src/Game.cs: {relativeDir}");
        Assert.True(File.Exists(gameUid), $"Missing Src/Game.cs.uid: {relativeDir}");
        Assert.False(File.Exists(Path.Combine(projectDir, "Src", "game.ts")), $"Legacy Src/game.ts remains in {relativeDir}");
        Assert.False(File.Exists(Path.Combine(projectDir, "Src", "main.ts")), $"Legacy Src/main.ts remains in {relativeDir}");
        Assert.False(File.Exists(Path.Combine(projectDir, "Src", "main.ts.uid")), $"Legacy Src/main.ts.uid remains in {relativeDir}");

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
        var codeDir = Path.Combine(projectDir, "Src");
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
        var codeDir = Path.Combine(projectDir, "Src");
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
