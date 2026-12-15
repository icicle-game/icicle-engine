using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

public sealed class LaunchForwardingTests : IDisposable
{
    private readonly string _tempRoot;

    public LaunchForwardingTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-launch-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    [Theory]
    [InlineData(null, 1, "single", 1)]
    [InlineData(null, 3, "parallel", 3)]
    [InlineData(ExecutorMode.Single, 3, "single", 1)]
    [InlineData(ExecutorMode.Parallel, 1, "parallel", 1)]
    public async Task LaunchForwardsTheRequestAndPicksTheExecutorByThreads(
        ExecutorMode? executor,
        int threads,
        string expectedExecutor,
        int expectedThreads)
    {
        var optionalBuilt = false;
        double configuredSpeed = -1;
        IHost? seenHost = null;

        var optional = new PluginDefinition("game.optional", build: (_, _) => optionalBuilt = true);
        var main = new PluginDefinition(
            "game.main",
            defaults: new JsonObject { ["speed"] = 1.0 },
            build: (_, cfg) => configuredSpeed = cfg["speed"]!.GetValue<double>(),
            start: (ctx, _, _) =>
            {
                seenHost = ctx.Host;
                return ValueTask.CompletedTask;
            });

        var wrappedCount = 0;
        await using var started = await OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePlugin = main,
            ExtraPlugins = [optional],
            Mode = AppMode.Edit,
            Without = ["game.optional"],
            Configure = new Dictionary<string, JsonObject>
            {
                ["game.main"] = new JsonObject { ["speed"] = 4.5 },
                ["icicle.app"] = new JsonObject { ["fixedStep"] = 0.02, ["seed"] = 999 },
            },
            Seed = 77u,
            ExecutorMode = executor,
            Threads = threads,
            WrapHost = native =>
            {
                wrappedCount++;
                return new TaggedHost(native);
            },
        });

        var app = started.App;
        Assert.False(optionalBuilt);
        Assert.Equal(4.5, configuredSpeed);
        Assert.Equal(AppMode.Edit, app.Mode);
        Assert.Equal(expectedThreads, app.Threads);
        Assert.Equal(expectedExecutor, app.ExecutorKind);
        Assert.Equal(77u, Convert.ToUInt32(app.World.GetResource(CoreResources.Rng)!["state"]));
        Assert.Equal(0.02f, Convert.ToSingle(app.World.GetResource(CoreResources.FixedTime)!["step"]), 3);
        Assert.IsType<TaggedHost>(seenHost);
        Assert.Equal(1, wrappedCount);
    }

    [Fact]
    public async Task LaunchRejectsFewerThanOneThread()
    {
        var err = await Assert.ThrowsAsync<IcicleError>(() => OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePlugin = new PluginDefinition("game.sim"),
            Threads = 0,
        }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, err.Code);
        Assert.Equal(2, HeadlessRunner.ExitCodeOf(err.Code));
    }

    [Fact]
    public async Task RunResultJsonRoundTripsAndDiffsFiles()
    {
        var gamePath = Path.Combine(_tempRoot, "CounterGame.cs");
        await File.WriteAllTextAsync(gamePath, """
            using System.Collections.Generic;
            using Icicle.Core;

            public static class CounterGame
            {
                public static IPlugin CreatePlugin()
                {
                    var score = ResourceDefinition.Define("game.Score", ComponentSchema.Create(("v", FieldSchema.U32)));
                    var step = SystemDefinition.Define(
                        "game.step",
                        ctx =>
                        {
                            var rng = (uint)ctx.World.GetResource(CoreResources.Rng)!["state"]!;
                            var cur = ctx.World.GetResource(score) is { } r ? (uint)r["v"]! : 0u;
                            ctx.World.InsertResource(score, ("v", cur + rng + 1u));
                        },
                        paramsMap: new Dictionary<string, SystemParam> { ["world"] = SystemParam.World() });
                    return new PluginDefinition(
                        "game.counter",
                        register: [score],
                        build: (app, _) => app.AddSystems(CoreSchedules.Update, [step]));
                }
            }
            """);

        var runA = await HeadlessRunner.RunHeadlessAsync(new RunOptions
        {
            Launch = new AppLaunchInputs { GamePath = gamePath, Seed = 1u },
            Frames = 4,
            HashEvery = 2,
        });
        var runB = await HeadlessRunner.RunHeadlessAsync(new RunOptions
        {
            Launch = new AppLaunchInputs { GamePath = gamePath, Seed = 2u },
            Frames = 4,
            HashEvery = 2,
        });

        Assert.True(runA.Ok);
        Assert.True(runB.Ok);

        var fileA = Path.Combine(_tempRoot, "a.json");
        var fileB = Path.Combine(_tempRoot, "b.json");
        await File.WriteAllTextAsync(fileA, JsonUtil.ToCompactJson(HeadlessRunner.RunResultToJson(runA)));
        await File.WriteAllTextAsync(fileB, JsonUtil.ToCompactJson(HeadlessRunner.RunResultToJson(runB)));

        var same = await HeadlessRunner.DiffRunFilesAsync(fileA, fileA);
        Assert.Null(same.Frame);

        var diff = await HeadlessRunner.DiffRunFilesAsync(fileA, fileB);
        Assert.Equal(0, diff.Frame);
        Assert.NotNull(diff.Differences);
        Assert.NotEmpty(diff.Differences);
    }

    [Fact]
    public async Task PluginOnlyLaunchWorksInTheWorkingDirectoryOneShotAndWithoutFilesInTheAppHost()
    {
        IHostFiles? oneShotFiles = null;
        await using (var started = await OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePlugin = new PluginDefinition("game.only"),
            WrapHost = h => { oneShotFiles = h.Files; return h; },
        }))
        {
            Assert.Equal(Directory.GetCurrentDirectory(), started.Root);
            Assert.NotNull(oneShotFiles);
        }

        var wrapped = false;
        IHostFiles? hostFiles = null;
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            WatchCode = false,
            RequestFrame = static _ => { },
            Launch = new AppLaunchInputs
            {
                GamePlugin = new PluginDefinition("game.only"),
                WrapHost = h => { wrapped = true; hostFiles = h.Files; return h; },
            },
        });
        Assert.True(wrapped);
        Assert.Null(hostFiles);
    }

    [Fact]
    public async Task GameModuleSceneResolvesFromTheWorkingDirectoryOneShotAndFromItsFolderInTheAppHost()
    {
        var gameFile = Path.Combine(_tempRoot, "Beside.cs");
        await File.WriteAllTextAsync(gameFile, "public static class Beside {}\n");
        await File.WriteAllTextAsync(Path.Combine(_tempRoot, "beside.scene"), "format = \"icicle.scene@1\"\nentities = []\n");
        var request = new AppLaunchInputs
        {
            GamePath = gameFile,
            GamePlugin = new PluginDefinition("game.beside"),
            ScenePath = "beside.scene",
        };

        var missing = await Assert.ThrowsAsync<IcicleError>(() => OpenedLaunch.StartAsync(request));
        Assert.Equal(IcicleErrorCodes.UnknownName, missing.Code);
        Assert.Contains("\"beside.scene\"", missing.Message, StringComparison.Ordinal);

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            WatchCode = false,
            RequestFrame = static _ => { },
            Launch = request,
        });
        Assert.NotNull(host.TryGetApp("main"));
    }

    [Fact]
    public void RoslynGameLoaderResolvesEngineAssembliesFromOutputDirectory()
    {
        var file = Path.Combine(_tempRoot, "MultiRefGame.cs");
        File.WriteAllText(file, """
            using Icicle.Audio;
            using Icicle.Core;
            using Icicle.Gpu;
            using Icicle.Render.Extract;

            public static class MultiRefGame
            {
                public static IPlugin CreatePlugin()
                {
                    _ = typeof(AudioPlugin);
                    _ = typeof(GpuTextureFormat);
                    _ = typeof(RenderPlugin);
                    return new PluginDefinition("game.multiref");
                }
            }
            """);

        using var rev = GameLoader.LoadFromSource(file, file);
        Assert.Equal("game.multiref", rev.Plugin.Name);
    }

    private sealed class TaggedHost(NativeHost inner) : IHost
    {
        public string? Name => inner.Name;
        public bool SharedMemory => inner.SharedMemory;
        public bool Threads => inner.Threads;
        public bool CanBlock => inner.CanBlock;
        public int CoreBudget => inner.CoreBudget;
        public double? Now() => inner.Now();
        public IHostFiles? Files => inner.Files;
    }
}
