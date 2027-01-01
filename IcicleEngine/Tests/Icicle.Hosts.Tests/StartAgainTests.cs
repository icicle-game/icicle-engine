using Icicle.Audio;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Browser;
using Icicle.Host.Desktop;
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
                        if (!start.Data.IsEmpty) return;
                        if (time.Frame == 5) _ = host.StartAgainAsync(new StartData(7, new byte[] { 3 }));
                        else if (time.Frame > 5) (System.AppContext.GetData("test.nextHasCome") as System.Threading.ManualResetEventSlim)?.Wait(100);
                    })],
                    startSync: (ctx, _) => host = ctx.Host);
            }
        }
        """;

    private async Task<NativeAppHost> OpenAsync(StartData? start = null, Action? onFrameAsked = null)
    {
        var game = Path.Combine(_root, "Game.cs");
        await File.WriteAllTextAsync(game, Source);
        await File.WriteAllTextAsync(Path.Combine(_root, "Start.scene"), "format = \"icicle.scene@1\"\nid = \"sc00000001\"\n\n[[entities]]\nid = \"hero\"\n");
        return await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = game, ScenePath = "Start.scene", Start = start },
            FixedDt = 1.0 / 60,
            RequestFrame = _ => onFrameAsked?.Invoke(),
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

    /// <summary>The App before is in the middle of a Step when the new one takes its place, and asks for its next frame after that.</summary>
    [Fact]
    public async Task TheNewAppGetsItsFramesThoughTheOneBeforeStillEndsAStep()
    {
        NativeAppHost host = null!;
        TaskCompletionSource isReady = new(TaskCreationOptions.RunContinuationsAsynchronously), isStepping = new(TaskCreationOptions.RunContinuationsAsynchronously);
        await using var opened = host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs
            {
                GamePlugin = new PluginDefinition("game", register: [SystemDefinition.Define("game.play", on: CoreSchedules.Update, run: (StartData start) =>
                {
                    if (start.Seed != 0) return;
                    var before = host.TryGetApp("main");
                    isStepping.SetResult();
                    Assert.True(SpinWait.SpinUntil(() => host.TryGetApp("main") != before, 20_000));
                })]),
            },
            FixedDt = 1.0 / 60,
            RequestFrame = _ => { },
            WatchCode = false,
            OnStartedAgain = (_, _) =>
            {
                isReady.SetResult();
                return isStepping.Task;
            },
        });
        var starts = host.TryGetApp("main")!.Host.StartAgainAsync(new StartData(1));
        await isReady.Task;
        host.Tick(0);
        await starts;
        host.Tick(0);
        Assert.Equal(1u, StepsOf(host.TryGetApp("main")!));
    }

    /// <summary>The new App steps on while the one before it is still being disposed.</summary>
    [Fact]
    public async Task WhatTheNewAppAsksOfTheWindowInItsFirstStepStays()
    {
        NativeAppHost? host = null;
        var native = new HostInputQueue();
        var router = new InputFocusRouter("main", native, static (_, _) => null);
        void Retain() => router.Retain(host!.Apps().Select(static app => (app.AppId, app.Instance)));
        await using var opened = host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs
            {
                GamePlugin = new PluginDefinition("game", requires: [InputPlugin.Instance],
                    register: [SystemDefinition.Define("game.play", on: CoreSchedules.Update, run: (InputFrameStore input, TimeData time) =>
                    {
                        if (time.Frame == 0) input.HostInput!.SetPointerLock("main", true);
                    })],
                    disposeSync: (_, _) =>
                    {
                        host!.Tick(0);
                        router.Route([new KeyInputEvent("main", KeyPhase.Down, "KeyW", "w")]);
                    }),
            },
            FixedDt = 1.0 / 60,
            RequestFrame = _ => { },
            WatchCode = false,
            Lend = appId => new LentHostOptions { Input = router.InputFor(appId) },
            OnAppsChanged = () =>
            {
                if (host is not null) Retain();
            },
        });
        Retain();
        host.Tick(0);
        Assert.True(native.PointerLocks["main"]);

        await host.StartAgainAsync("main", new StartData(1));
        Assert.True(native.PointerLocks["main"]);
        host.Tick(0);
        Assert.True(host.TryGetApp("main")!.World.Resource<InputStateStore>().IsKeyDown("KeyW"));
    }

    /// <summary>Keeps every write back until <see cref="Goes"/> is done.</summary>
    private sealed class SlowStorage : HostStorage
    {
        private readonly MemoryStorage _disk = new();
        public TaskCompletionSource Goes { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public override string Backend => "slow";
        protected internal override ValueTask<string?> ReadAsync(string key, CancellationToken cancellationToken) => _disk.GetAsync(key, cancellationToken);
        protected internal override ValueTask DeleteAsync(string key, CancellationToken cancellationToken) => _disk.RemoveAsync(key, cancellationToken);
        protected internal override ValueTask<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken) => _disk.KeysAsync(prefix, cancellationToken);
        protected internal override async ValueTask PutAsync(string key, string value, CancellationToken cancellationToken)
        {
            await Goes.Task;
            await _disk.SetAsync(key, value, cancellationToken);
        }
    }

    [Fact]
    public async Task TheNextRoundReadsWhatTheOneBeforeSavedLastAndStaysPaused()
    {
        var disk = new SlowStorage();
        List<string?> read = [];
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs
            {
                GamePlugin = new PluginDefinition("game", requires: [StoragePlugin.Instance], start: async (ctx, _, cancel) => read.Add(await ctx.World.Resource<HostStorage>().GetAsync("level", cancel))),
            },
            FixedDt = 1.0 / 60,
            RequestFrame = _ => { },
            WatchCode = false,
            Lend = _ => new LentHostOptions { Storage = disk },
        });
        await new ProtocolClient(host.Connect("main")).CallAsync("app.pause", []);
        host.TryGetApp("main")!.World.Resource<HostStorage>().Write("level", "2");
        var starts = host.StartAgainAsync("main", new StartData(1));
        await Task.WhenAny(starts, Task.Delay(300));
        var isEarly = read.Count > 1;
        disk.Goes.SetResult();
        await starts;
        Assert.False(isEarly);
        Assert.Equal([null, "2"], read);

        host.Tick(0);
        Assert.Equal(0u, StepsOf(host.TryGetApp("main")!));
    }

    /// <summary>A game asks in one Step after another until it is over.</summary>
    [Fact]
    public async Task AnAppIsPutInThePlaceOfAnotherOnce()
    {
        await using var host = await OpenAsync(new StartData(1, new byte[] { 1 }));
        var before = host.TryGetApp("main")!;
        var first = before.Host.StartAgainAsync(new StartData(2, new byte[] { 2 }));
        var second = before.Host.StartAgainAsync(new StartData(3, new byte[] { 3 }));
        // The first that asks gets it, whichever thread is the first to run.
        Assert.True(second.IsFaulted);
        await Assert.ThrowsAsync<IcicleError>(() => second);
        await first;
        var next = host.TryGetApp("main")!;
        Assert.Equal(2u, next.World.Resource<StartData>().Seed);
        // One that is over still ends its last Step.
        await Assert.ThrowsAsync<IcicleError>(() => before.Host.StartAgainAsync(new StartData(4, new byte[] { 4 })));
        Assert.Same(next, host.TryGetApp("main"));
        Assert.DoesNotContain(before.Log.Read().Records, static line => line.Level == LogLevel.Error);

        // After one that failed the game can ask again.
        var game = Path.Combine(_root, "Game.cs");
        await File.WriteAllTextAsync(game, "this is no game");
        await Assert.ThrowsAnyAsync<Exception>(() => next.Host.StartAgainAsync(new StartData(5)));
        await File.WriteAllTextAsync(game, Source);
        await next.Host.StartAgainAsync(new StartData(6));
        Assert.Equal(6u, host.TryGetApp("main")!.World.Resource<StartData>().Seed);
    }

    [Fact]
    public async Task NothingHoldsAnAppThatIsOver()
    {
        await using var host = await OpenAsync(new StartData(1, new byte[] { 1 }));
        List<WeakReference> over = [];
        for (var round = 0; round < 6; round++) over.AddRange(await NextRoundAsync(host, isRebuilt: round % 2 != 0));
        for (var i = 0; i < 20 && over.Any(static app => app.IsAlive); i++)
        {
            await Task.Delay(20);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.DoesNotContain(over, static app => app.IsAlive);

        // The App, and the code of the game that was loaded for it.
        static async Task<WeakReference[]> NextRoundAsync(NativeAppHost host, bool isRebuilt)
        {
            var app = host.TryGetApp("main")!;
            var mark = app.Registry.GetEntry(ComponentDefinition.Kind, "game.Mark")!.Value.GetType().GenericTypeArguments[0];
            WeakReference[] before = [new(app), new(System.Runtime.Loader.AssemblyLoadContext.GetLoadContext(mark.Assembly))];
            (app, mark) = (null!, null!);
            host.Tick(0);
            await (isRebuilt ? host.RebuildAsync("main") : host.StartAgainAsync("main", new StartData(1, new byte[] { 1 })));
            host.Tick(0);
            return before;
        }
    }

    [Fact]
    public async Task TheNextAppGoesOnWhenItComesInTheMiddleOfAStepOfTheOneBefore()
    {
        using var hasCome = new ManualResetEventSlim();
        AppContext.SetData("test.nextHasCome", hasCome);
        try
        {
            var stepping = 0;
            // The one before asks for its frames in its Steps, and the next one when it takes its place.
            await using var host = await OpenAsync(onFrameAsked: () => { if (Environment.CurrentManagedThreadId != stepping) hasCome.Set(); });
            hasCome.Reset();
            stepping = Environment.CurrentManagedThreadId;
            var menu = host.TryGetApp("main")!;
            while (!hasCome.IsSet) host.Tick(0);
            Assert.NotSame(menu, host.TryGetApp("main"));
            FirstSteps(host);
        }
        finally { AppContext.SetData("test.nextHasCome", null); }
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

    /// <summary>The sound of a phone is there once, for all games that follow each other.</summary>
    [Fact]
    public async Task AGameOnAPhoneIsHeardAfterItStartedAgain()
    {
        var bundle = await PublishedGameTests.WriteBundleAsync(Path.Combine(_root, "bundle"));
        var audio = new NativeHostTests.CountingAudio();
        await using (var phone = new MobileGame { Audio = audio })
        {
            phone.Lifecycle.SetActive(true);
            phone.Lifecycle.SetSurfaceReady(true);
            await phone.StartAsync(bundle, Path.Combine(_root, "player"), static () => new PluginDefinition("game", requires: [PluginRef.From(AudioPlugin.Instance)]), EnginePlugins.None, splash: false, default);
            var menu = phone.App!;
            var asked = menu.Host.StartAgainAsync(new StartData(1));
            for (var frame = 0; frame < 2; frame++) phone.Lifecycle.Frame(0);
            await asked;
            Assert.NotSame(menu, phone.App);
            Assert.True(menu.IsDisposed);
            Assert.False(audio.Disposed);
            Assert.Equal("counting", phone.App!.Host.Audio!.Backend);
        }
        Assert.True(audio.Disposed);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AGameOnAPageOrAPhoneEndsBeforeItStartsAgainAndGoesAsOnTheDesktop(bool isPhone)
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
            return WorldHasher.Compute(app.World).Hash;
        }

        using var published = await PublishedGame.OpenAsync(new PublishedGameOptions { BundleDir = bundle, Game = Game, SettingsDir = _root, PlayerStorage = _ => new MemoryStorage() });
        await using var desktop = await OpenedLaunch.StartAsync(published.Launch with { Start = new StartData(7, new byte[] { 3 }) });
        var expected = HashAfterThree(desktop.App, () => desktop.App.Step(0));

        List<string> failures = [];
        var bridge = await BrowserHostTests.FakeBrowserBridge.ServingAsync(bundle);
        await using var phone = new MobileGame();
        await using var web = isPhone ? null : await PublishedWebGame.StartAsync(bridge, "https://cdn.test/game", Game, EnginePlugins.None, failures.Add);
        if (isPhone)
        {
            phone.Lifecycle.SetActive(true);
            phone.Lifecycle.SetSurfaceReady(true);
            await phone.StartAsync(bundle, Path.Combine(_root, "player"), Game, EnginePlugins.None, splash: false, default);
        }
        App Now() => web?.App ?? phone.App!;
        // Every frame comes at the same time, so a Step has no length.
        void Frame()
        {
            if (!isPhone) bridge.PumpOneFrame(0);
            phone.Lifecycle.Frame(0);
            if (phone.Lifecycle.FailureCode is { } code) failures.Add(code);
        }

        var menu = Now();
        for (var frame = 0; frame < 5 && asked is null; frame++) Frame();
        Assert.Same(menu, Now());
        Frame();
        await asked!;

        Assert.True(menu.IsDisposed);
        if (!isPhone) Assert.Single(bridge.AttachedCanvases);
        // The last frame that the App before had asked for is still to come.
        for (var frame = 0; frame < 2 && StepsOf(Now()) == 0; frame++) Frame();
        Assert.Equal(expected, HashAfterThree(Now(), Frame, done: 1));
        Assert.Empty(failures);

        broken = true;
        var last = Now();
        var again = last.Host.StartAgainAsync(new StartData(1));
        await Assert.ThrowsAsync<IcicleError>(() => last.Host.StartAgainAsync(new StartData(1)));
        for (var frame = 0; frame < 2; frame++) Frame();
        await Assert.ThrowsAsync<InvalidOperationException>(() => again);
        Frame();
        Assert.Equal("ICICLE-START", Assert.Single(failures.Distinct()));
        Assert.True(last.IsDisposed);
        Assert.Empty(bridge.AttachedCanvases);
    }
}
