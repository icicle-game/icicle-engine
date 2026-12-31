using Icicle.Core;
using Icicle.Host.Browser;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

public sealed class StartAgainTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("icicle-start-again-").FullName;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>Goes by its seed, by the data it was started with and by a static field, and starts itself again in its fifth Step.</summary>
    private const string Source = """
        using Icicle.Core;

        [IcicleComponent("game.Mark")]
        public partial struct Mark { public float Value; public int Kept; public int Level; }

        public static class Game
        {
            private static int _kept;

            public static IPlugin CreatePlugin()
            {
                IHost host = null!;
                return new PluginDefinition("game",
                    register: [Mark.Definition, SystemDefinition.Define("game.play", on: CoreSchedules.Update, run: (Rng random, StartData start, TimeData time, Commands commands) =>
                    {
                        commands.Spawn(new Mark { Value = random.Next(), Kept = ++_kept, Level = start.Data.IsEmpty ? 0 : start.Data.Span[0] });
                        if (start.Data.IsEmpty && time.Frame == 5) _ = host.StartAgainAsync(new StartData(7, new byte[] { 3 }));
                    })],
                    startSync: (ctx, _) => host = ctx.Host);
            }
        }
        """;

    private async Task<NativeAppHost> OpenAsync(StartData? start = null)
    {
        var game = Path.Combine(_root, "Game.cs");
        await File.WriteAllTextAsync(game, Source);
        await File.WriteAllTextAsync(Path.Combine(_root, "Start.scene"), "format = \"icicle.scene@1\"\nid = \"sc00000001\"\n\n[[entities]]\nid = \"hero\"\n");
        return await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = game, ScenePath = "Start.scene", Start = start },
            FixedDt = 1.0 / 60,
            RequestFrame = _ => { },
            WatchCode = false,
        });
    }

    private static uint StepsOf(App app) => app.World.GetResource(CoreResources.Time).Frame;

    /// <summary>The World Hashes of the first ten Steps of the App that <paramref name="host"/> has now.</summary>
    private static List<string> FirstSteps(NativeAppHost host)
    {
        var app = host.TryGetApp("main")!;
        List<string> hashes = [];
        while (hashes.Count < 10)
        {
            host.Tick(0);
            Assert.Equal((uint)hashes.Count + 1, StepsOf(app));
            hashes.Add(WorldHasher.Compute(app.World).Hash);
        }
        return hashes;
    }

    [Fact]
    public async Task AGameThatStartsItselfAgainGoesAsItDoesWhenOpenedWithTheSameStart()
    {
        await using var first = await OpenAsync(new StartData(7, new byte[] { 3 }));
        var expected = FirstSteps(first);

        await using var host = await OpenAsync();
        var menu = host.TryGetApp("main")!;
        // It goes on until the other has come.
        while (host.TryGetApp("main") == menu)
        {
            if (StepsOf(menu) < 8) host.Tick(0);
            else await Task.Delay(5);
        }
        Assert.NotNull(host.TryGetApp("main")!.World.FindBySceneId("hero"));
        Assert.Equal(expected, FirstSteps(host));

        // Also after its code was changed, which keeps the World as it was then.
        await host.RebuildAsync("main");
        Assert.True(host.TryGetApp("main")!.World.AliveEntityCount > 5);
        await host.StartAgainAsync("main", new StartData(7, new byte[] { 3 }));
        Assert.Equal(expected, FirstSteps(host));
    }

    [Fact]
    public async Task AGameThatCannotStartAgainGoesOn()
    {
        await using var host = await OpenAsync(new StartData(1, new byte[] { 1 }));
        var before = host.TryGetApp("main")!;
        await File.WriteAllTextAsync(Path.Combine(_root, "Game.cs"), "this is no game");
        await Assert.ThrowsAnyAsync<Exception>(() => host.StartAgainAsync("main", new StartData(2)));
        Assert.Same(before, host.TryGetApp("main"));
        Assert.Contains(before.Log.Read().Records, static line => line.Level == LogLevel.Error && line.Message.StartsWith("The game did not start again: ", StringComparison.Ordinal));
        host.Tick(0);
        Assert.Equal(1u, StepsOf(before));
    }

    [Fact]
    public async Task AWebGameStartsAgainOnTheSameCanvasAndGoesAsOnTheDesktop()
    {
        var bundle = await PublishedGameTests.WriteBundleAsync(Path.Combine(_root, "bundle"));
        var mark = ComponentDefinition.Define("game.Mark", ComponentSchema.Create(("value", FieldSchema.F32), ("kept", FieldSchema.I32)));
        var broken = false;
        Task? asked = null;
        IPlugin Game()
        {
            if (broken) throw new InvalidOperationException("There is no game any more.");
            var kept = 0;
            IHost host = null!;
            return new PluginDefinition("game",
                register: [mark, SystemDefinition.Define("game.play", on: CoreSchedules.Update, run: (Rng random, StartData start, TimeData time, Commands commands) =>
                {
                    commands.Spawn(mark.Init(("value", random.Next()), ("kept", ++kept)));
                    if (start.Data.IsEmpty && time.Frame == 3) asked = host.StartAgainAsync(new StartData(7, new byte[] { 3 }));
                })],
                startSync: (ctx, _) => host = ctx.Host);
        }
        static string HashAfterThree(App app, Action step, int done = 0)
        {
            for (var i = done; i < 3; i++) step();
            Assert.Equal((3u, 4), (StepsOf(app), app.World.AliveEntityCount));
            return WorldHasher.Compute(app.World, app.Assets.ResolveCanonicalForHash).Hash;
        }

        using var published = await PublishedGame.OpenAsync(new PublishedGameOptions { BundleDir = bundle, Game = Game, SettingsDir = _root, PlayerStorage = _ => new MemoryStorage() });
        await using var desktop = await OpenedLaunch.StartAsync(published.Launch with { Start = new StartData(7, new byte[] { 3 }) });
        // Every frame of the page comes at the same time, so a Step has no length.
        var expected = HashAfterThree(desktop.App, () => desktop.App.Step(0));

        var bridge = new BrowserHostTests.FakeBrowserBridge();
        foreach (var file in new[] { "project.icicle", "content/base-1.icpak" })
            bridge.HttpResponses[$"https://cdn.test/game/{file}"] = new BrowserFetchResult(200, "OK", "application/octet-stream", await File.ReadAllBytesAsync(Path.Combine(bundle, file)));
        bridge.HttpResponses["https://cdn.test/game/content/packs.json"] =
            new BrowserFetchResult(200, "OK", "application/json", System.Text.Encoding.UTF8.GetBytes(ContentPack.FormatPackIndex(["base-1.icpak"])));
        List<string> failures = [];
        await using var web = await PublishedWebGame.StartAsync(bridge, "https://cdn.test/game", Game, EnginePlugins.None, failures.Add);
        var menu = web.App;
        for (var frame = 0; frame < 5 && asked is null; frame++) bridge.PumpOneFrame(0);
        Assert.Same(menu, web.App);
        bridge.PumpOneFrame(0);
        await asked!;

        Assert.True(menu.IsDisposed);
        Assert.Single(bridge.AttachedCanvases);
        // The last frame that the App before had asked for is still to come.
        for (var frame = 0; frame < 2 && StepsOf(web.App) == 0; frame++) bridge.PumpOneFrame(0);
        Assert.Equal(expected, HashAfterThree(web.App, () => bridge.PumpOneFrame(0), done: 1));
        Assert.Empty(failures);

        broken = true;
        var again = web.App.Host.StartAgainAsync(new StartData(1));
        await Assert.ThrowsAsync<IcicleError>(() => web.App.Host.StartAgainAsync(new StartData(1)));
        for (var frame = 0; frame < 2; frame++) bridge.PumpOneFrame(0);
        await Assert.ThrowsAsync<InvalidOperationException>(() => again);
        Assert.Equal(["ICICLE-START"], failures);
        Assert.Empty(bridge.AttachedCanvases);
    }
}
