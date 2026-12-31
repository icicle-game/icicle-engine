using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

/// <summary>What an App of a desktop editing session does when another program changes the files of its Project.</summary>
public sealed class AssetWatchTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("icicle-watch-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private void Write(string path, string text)
    {
        var full = Path.Combine(_root, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, text);
    }

    private static string Hill(int size) => $"id = \"h222222222\"\nformat = \"icicle.terrain@2\"\nsize = {size}\n";

    private async Task<(NativeAppHost Host, ProtocolClient Client)> StartAsync()
    {
        TestProject.Write(_root, """
            using Icicle.Core;
            public static class Game
            {
                public static IPlugin CreatePlugin() =>
                    new PluginDefinition("game.watched", requires: [new PluginDefinition("icicle.terrain", register: [TerrainField.Kind])]);
            }
            """);
        var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = _root, Mode = AppMode.Edit },
            Paused = true,
            RequestFrame = _ => { },
        });
        return (host, new ProtocolClient(host.Connect("main")));
    }

    private static async Task<List<string>> ChangedAsync(ProtocolClient client) =>
        [.. (await client.CallAsync("asset.file_changes"))!["paths"]!.AsArray().Select(static p => p!.GetValue<string>())];

    private static async Task UntilAsync(Func<Task<bool>> shown)
    {
        for (var deadline = Environment.TickCount64 + 20_000; !await shown(); await Task.Delay(10))
            Assert.True(Environment.TickCount64 < deadline, "The change never showed.");
    }

    [Fact]
    public async Task ChangesOfAnotherProgramReachTheAppAndItsOwnWritesAreToldOnce()
    {
        Write("Assets/Hill.terrain", Hill(64));
        var (host, client) = await StartAsync();
        await using var _ = host;
        async Task<int?> SizeAsync()
        {
            await client.CallAsync("app.step", new JsonObject { ["frames"] = 1 });
            var info = await client.CallAsync("asset.info", new JsonObject { ["ref"] = "icicle.terrain:h222222222" });
            return info!["details"]?["size"]?.GetValue<int>();
        }
        await client.CallAsync("asset.load", new JsonObject { ["ref"] = "icicle.terrain:h222222222" });
        await UntilAsync(async () => await SizeAsync() == 64);

        // Its own write, then a file and a whole folder from outside.
        await client.CallAsync("asset.write", new JsonObject { ["path"] = "Assets/Own.terrain", ["text"] = "format = \"icicle.terrain@2\"\nsize = 128\n" });
        Write("Assets/Hill.terrain", Hill(192));
        Write("made/Deep/New.terrain", "format = \"icicle.terrain@2\"\nsize = 256\n");
        Directory.Move(Path.Combine(_root, "made"), Path.Combine(_root, "Assets", "Made"));

        await UntilAsync(async () => await SizeAsync() == 192);
        await UntilAsync(async () => (await ChangedAsync(client)).Contains("Assets/Made/Deep/New.terrain"));
        Assert.Single(await ChangedAsync(client), static p => p == "Assets/Own.terrain");
        await UntilAsync(async () => AssetId.IsValid((string?)(await client.CallAsync("asset.resolve", new JsonObject { ["ref"] = "Assets/Made/Deep/New.terrain" }))!["id"]));

        File.Delete(Path.Combine(_root, "Assets", "Hill.terrain"));
        await UntilAsync(async () => (await ChangedAsync(client)).Count(static p => p == "Assets/Hill.terrain") == 2);
        await host.TryGetApp("main")!.Assets.SettledAsync();
    }

    [Fact]
    public async Task AFolderMovesWithAllThatIsInItAndTheMoveIsToldOnce()
    {
        Write("Assets/Old/Hill.terrain", Hill(64));
        Write("Assets/Old/Deep/Note.txt", "note");
        // Longer than an array can be, so the App cannot read it whole.
        using (var film = File.Create(Path.Combine(_root, "Assets", "Old", "Film.bin"))) film.SetLength(1L << 31);
        var (host, client) = await StartAsync();
        await using var _ = host;

        await client.CallAsync("asset.move", new JsonObject { ["from"] = "Assets/Old", ["to"] = "Assets/New/Place" });
        Write("Assets/Later.txt", "later");
        await UntilAsync(async () => (await ChangedAsync(client)).Contains("Assets/Later.txt"));

        Assert.False(Directory.Exists(Path.Combine(_root, "Assets", "Old")));
        Assert.Equal(1L << 31, new FileInfo(Path.Combine(_root, "Assets", "New", "Place", "Film.bin")).Length);
        Assert.Equal("Assets/New/Place/Hill.terrain", (string?)(await client.CallAsync("asset.resolve", new JsonObject { ["ref"] = "h222222222" }))!["path"]);
        var told = await ChangedAsync(client);
        foreach (var path in new[] { "Assets/Old/Hill.terrain", "Assets/New/Place/Hill.terrain", "Assets/New/Place/Deep/Note.txt" })
            Assert.Single(told, path);
    }

    [Fact]
    public async Task AnAssetsFolderMadeLaterIsWatchedToo()
    {
        var (host, client) = await StartAsync();
        await using var _ = host;

        Write("Assets/Hill.terrain", Hill(64));

        await UntilAsync(async () => (await ChangedAsync(client)).Contains("Assets/Hill.terrain"));
        await host.TryGetApp("main")!.Assets.SettledAsync();
    }

    [Fact]
    public async Task AChangeIsToldOfAFileThatCannotBeReadAndOfTheFileALinkLeadsTo()
    {
        if (OperatingSystem.IsWindows()) return;
        var assets = Path.Combine(_root, "Assets");
        Write("Assets/Locked.bin", "1");
        Write("Elsewhere/Real.bin", "1");
        File.CreateSymbolicLink(Path.Combine(assets, "Link.bin"), Path.Combine(_root, "Elsewhere", "Real.bin"));
        File.SetUnixFileMode(Path.Combine(assets, "Locked.bin"), UnixFileMode.UserWrite);
        var told = new TaskCompletionSource<IReadOnlyList<string>>();
        using var watch = new FileAssetSource(new AssetMount("game", "", assets), watch: true).Watch(told.SetResult);

        File.AppendAllText(Path.Combine(_root, "Elsewhere", "Real.bin"), "2");
        File.AppendAllText(Path.Combine(assets, "Locked.bin"), "2");

        Assert.Equal(["Link.bin", "Locked.bin"], await told.Task.WaitAsync(TimeSpan.FromSeconds(20)));
    }
}
