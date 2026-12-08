using System.Globalization;
using System.Text.RegularExpressions;
using Icicle.Host.Native;

namespace Icicle.Cli.Tests;

public sealed class ExamplesAndTemplatesTests
{
    public static TheoryData<string, string?> AllProjects => new()
    {
        { "Templates/Template2D", "ky63xbsjc3" },
        { "Templates/Template3D", "ky63xbsjc3" },
        { "Templates/StressEcsGeometry", "z6b4gw1pqd" },
        { "Templates/StressParticles", "rfabggqb87" },
        { "Templates/StressPhysics", "hpedsjpn6a" },
        { "Templates/StressSprites", "wqvat7r4jj" },
        { "Templates/StressGiLighting", "e865r7bdae" },
        { "Templates/StressUiAnimation", "m6w71afd0m" },
        { "Templates/Crowd", "p6tp7nj4rd" },
        { "Templates/GlassAndShadows", "g7s3k9m2p4" },
        { "Templates/Hello", null },
        { "Templates/Orrery", "evp6skhhw0" },
        { "Templates/Particles", "bdw6bbt0c9" },
        { "Templates/PbrEnvProbes", "p8r2k6m4n9" },
        { "Templates/PhysicsPile", "rx3ejv012v" },
        { "Templates/RealtimeGi", "t6tzh71bc7" },
        { "Templates/Showcase", "w1a4hyxtyj" },
        { "Templates/Swarm", "st7v2ewyhr" },
        { "Templates/UiUpscale", "zrjyjqbm9p" },
        { "Templates/VirtualGeometry", "e832kyftpd" },
        { "Templates/WorldStreaming", "ws7m2k9p4a" },
        { "Templates/CharacterRig", "cr7m2k9p4a" },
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

    [Theory]
    [InlineData("Templates/Template3D", "cube")]
    [InlineData("Templates/Template2D", "disc")]
    [InlineData("Templates/Showcase", "mascot")]
    [InlineData("Templates/RealtimeGi", "toon-mascot")]
    [InlineData("Templates/VirtualGeometry", "hero-knot")]
    public async Task SpinningEntityKeepsUnitRotationAfterManySteps(string relativeDir, string entityId)
    {
        var projectDir = Path.Combine(RepoRoot(), relativeDir);
        var saved = Path.Combine(Path.GetTempPath(), $"icicle-spin-{Guid.NewGuid():N}.scene");
        try
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var code = await CliApp.RunAsync(
                ["run", projectDir, "--adapter", "software", "--frames", "300", "--save", saved],
                new CliIo(stdout, stderr));
            Assert.True(code == 0, $"run failed for {relativeDir} (exit {code}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");

            var scene = await File.ReadAllTextAsync(saved);
            var match = Regex.Match(
                scene,
                $"id = \"{Regex.Escape(entityId)}\"(?:(?!\\[\\[entities\\]\\]).)*?rotation = \\[([^\\]]*)\\]",
                RegexOptions.Singleline);
            Assert.True(match.Success, $"No rotation saved for {entityId} in {relativeDir}:\n{scene}");
            var q = match.Groups[1].Value.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
            var norm = Math.Sqrt(q.Sum(v => v * v));
            Assert.True(Math.Abs(norm - 1.0) < 1e-6, $"{relativeDir} {entityId} rotation norm drifted to {norm:R}");
        }
        finally
        {
            File.Delete(saved);
        }
    }
}
