using System.Text;
using Icicle.Core;
using Icicle.Host.Desktop;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

[Collection(NativeWindowCollection.Name)]
public sealed class PublishedGameTests : IDisposable
{
    private const string StorageId = "0123456789abcdef0123456789abcdef";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"icicle-published-{Guid.NewGuid():N}");

    public PublishedGameTests() => Directory.CreateDirectory(_root);

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
                Directory.Delete(_root, recursive: true);
        }
        catch
        {
            // Best-effort cleanup.
        }
    }

    /// <summary>Writes a baked bundle: the Project Manifest and one Content Pack whose start Scene holds one entity.</summary>
    internal static async Task<string> WriteBundleAsync(string dir, IReadOnlyDictionary<string, byte[]>? assemblies = null,
        ContentGameEntry? gameEntry = null)
    {
        Directory.CreateDirectory(Path.Combine(dir, AssetManifest.ContentDirName));
        await File.WriteAllTextAsync(Path.Combine(dir, ProjectManifestCodec.FileName), $"""
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            startScene = "icicle.scene:sc00000001"
            assets = "Assets"
            code = "Src"

            [settings]
            storageId = "{StorageId}"
            """);
        await ContentPackStore.WritePackAtomicAsync(Path.Combine(dir, AssetManifest.ContentDirName, "base-1.icpak"), new ContentPackWriteRequest
        {
            BuildTimestamp = 1,
            Assets = new Dictionary<string, byte[]>
            {
                ["Assets/Main.scene"] = "format = \"icicle.scene@1\"\nid = \"sc00000001\"\n\n[[entities]]\nid = \"hero\"\n"u8.ToArray(),
                ["Assets/Empty.scene"] = "format = \"icicle.scene@1\"\nid = \"sc00000002\"\n"u8.ToArray(),
            },
            Ids = new Dictionary<string, string>
            {
                ["Assets/Main.scene"] = "sc00000001",
                ["Assets/Empty.scene"] = "sc00000002",
            },
            Assemblies = assemblies,
            GameEntry = gameEntry,
        });
        return dir;
    }

    private static PluginDefinition EntityCounter(List<int> seen) => new("test.counter", register: [
        SystemDefinition.Define("test.count", ctx => seen.Add(ctx.World.AliveEntityCount), on: CoreSchedules.Update,
            paramsMap: new() { ["world"] = SystemParam.World() }),
    ]);

    private static void UseNullWindowPlatform()
    {
        Environment.SetEnvironmentVariable("ICICLE_GLFW_PLATFORM", "null");
        DesktopNativeAddon.Load().SetEnv("ICICLE_GLFW_PLATFORM", "null");
    }

    [Theory]
    [InlineData("--bogus")]
    [InlineData("--frames", "abc")]
    [InlineData("--adapter", "bogus")]
    [InlineData("--upscaler", "bogus")]
    [InlineData("--threads", "257")]
    [InlineData("--executor", "single", "--threads", "2")]
    [InlineData("--software", "--adapter", "hardware")]
    [InlineData("stray")]
    public async Task PublishedDesktopGameRefusesUnknownFlagsAndBadValuesBeforeOpeningItsBundle(params string[] args)
    {
        // An empty folder: any attempt to open it would fail as a start failure (1), not a usage error (2).
        var code = await PublishedDesktopGame.RunAsync(_root, ["--headless", .. args], "Demo", () => new PluginDefinition("test.game"), [], baked: true);
        Assert.Equal(2, code);
    }

    [Theory]
    [InlineData("--help")]
    [InlineData("-h")]
    public async Task PublishedDesktopGamePrintsHelpWithoutStarting(string flag)
    {
        Assert.Equal(0, await PublishedDesktopGame.RunAsync(_root, ["--headless", flag], "Demo", () => new PluginDefinition("test.game"), [], baked: true));
    }

    [Fact]
    public async Task PublishedDesktopGameStartsItsBundleWithTheStartSceneOrTheNamedOne()
    {
        UseNullWindowPlatform();
        var bundle = await WriteBundleAsync(Path.Combine(_root, "bundle"));
        var seen = new List<int>();
        string[] args = ["--headless", "--frames", "2", "--adapter", "software", "--executor", "single"];

        Assert.Equal(0, await PublishedDesktopGame.RunAsync(bundle, args, "Demo", () => EntityCounter(seen), [], baked: true));
        Assert.NotEmpty(seen);
        Assert.All(seen, count => Assert.Equal(1, count));

        seen.Clear();
        Assert.Equal(0, await PublishedDesktopGame.RunAsync(bundle, [.. args, "--scene", "Assets/Empty.scene"], "Demo", () => EntityCounter(seen), [], baked: true));
        Assert.NotEmpty(seen);
        Assert.All(seen, count => Assert.Equal(0, count));
    }

    [Fact]
    public async Task PublishedDesktopGameTellsItsGameItTakesThePlayersSavedEcsSettings()
    {
        UseNullWindowPlatform();
        var bundle = await WriteBundleAsync(Path.Combine(_root, "bundle"));
        LaunchPolicy? seen = null;
        var game = new PluginDefinition("test.game", startSync: (ctx, _) =>
            seen = ctx.World.GetObjectResource<LaunchPolicy>(LaunchPolicy.Resource));

        Assert.Equal(0, await PublishedDesktopGame.RunAsync(bundle,
            ["--headless", "--frames", "1", "--adapter", "software", "--executor", "parallel", "--threads", "2"], "Demo", () => game, [], baked: true));
        Assert.Equal(new LaunchPolicy(EcsPreference: true, ExecutorMode.Parallel, Workers: 2, Baked: true), seen);
    }

    [Fact]
    public async Task PublishedDesktopGameStartsALooseBundleFromItsAssets()
    {
        UseNullWindowPlatform();
        var bundle = Path.Combine(_root, "loose");
        Directory.CreateDirectory(Path.Combine(bundle, "Assets"));
        await File.WriteAllTextAsync(Path.Combine(bundle, ProjectManifestCodec.FileName), """
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            startScene = "icicle.scene:sc00000001"
            assets = "Assets"
            code = "Src"
            
            [settings]
            storageId = "0123456789abcdef0123456789abcdef"
            """);
        await File.WriteAllTextAsync(Path.Combine(bundle, "Assets", "Main.scene"),
            "id = \"sc00000001\"\nformat = \"icicle.scene@1\"\n\n[[entities]]\nid = \"hero\"\n");
        var seen = new List<int>();

        Assert.Equal(0, await PublishedDesktopGame.RunAsync(bundle, ["--headless", "--frames", "2", "--adapter", "software"], "Demo",
            () => EntityCounter(seen), [], baked: false));
        Assert.NotEmpty(seen);
        Assert.All(seen, count => Assert.Equal(1, count));
    }

    [Fact]
    public async Task PublishedDesktopGameLoadsASplitGameFromItsPacks()
    {
        UseNullWindowPlatform();
        var marker = Path.Combine(_root, "split-ran.txt");
        var dll = ContentPackStoreTests.CompileAssembly("Split.Game", $$"""
            using System.Collections.Generic;
            using System.IO;
            using Icicle.Core;
            namespace Split;
            public static class Entry
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("split.game", register: new IRegistrable[]
                {
                    SystemDefinition.Define("split.mark", ctx => File.WriteAllText({{SymbolDisplay(marker)}}, ctx.World.AliveEntityCount.ToString()),
                        new Dictionary<string, SystemParam> { ["world"] = SystemParam.World() }, on: CoreSchedules.Update),
                });
            }
            """);
        var bundle = await WriteBundleAsync(Path.Combine(_root, "split"),
            new Dictionary<string, byte[]> { ["Split.Game.dll"] = dll }, new ContentGameEntry("Split.Game.dll", "Split.Entry", "CreatePlugin"));

        Assert.Equal(0, await PublishedDesktopGame.RunAsync(bundle, ["--headless", "--frames", "2", "--adapter", "software"], "Demo", game: null, [], baked: true));
        Assert.Equal("1", await File.ReadAllTextAsync(marker));
    }

    [Fact]
    public async Task PublishedDesktopSavesDoNotFollowTitle()
    {
        UseNullWindowPlatform();
        var bundle = await WriteBundleAsync(Path.Combine(_root, "bundle"));
        var roots = new List<string>();
        var game = new PluginDefinition("test.game", startSync: (ctx, _) =>
            roots.Add(((NativeStorage)ctx.World.GetObjectResource<IHostStorage>(StoragePlugin.Resource)!).Root));

        foreach (var title in new[] { "A", "B" })
            Assert.Equal(0, await PublishedDesktopGame.RunAsync(bundle,
                ["--headless", "--frames", "1", "--adapter", "software", "--title", title], "Demo", () => game, [], baked: true));
        Assert.Equal(2, roots.Count);
        Assert.Equal(roots[0], roots[1]);
        Assert.Equal($"project-{StorageId}", Path.GetFileName(roots[0]));
    }

    private static string SymbolDisplay(string text) => "@\"" + text.Replace("\"", "\"\"", StringComparison.Ordinal) + "\"";
}
