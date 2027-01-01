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
    [InlineData(null, 1, ExecutorMode.Single, 1)]
    [InlineData(null, 3, ExecutorMode.Parallel, 3)]
    [InlineData(ExecutorMode.Single, 3, ExecutorMode.Single, 1)]
    [InlineData(ExecutorMode.Parallel, 1, ExecutorMode.Parallel, 1)]
    public async Task LaunchForwardsTheRequestAndPicksTheExecutorByThreads(
        ExecutorMode? executor,
        int threads,
        ExecutorMode expectedExecutor,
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
            Engine = new([optional], []),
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
        // Only a published Game takes the player's saved ECS settings.
        Assert.Equal(new LaunchPolicy(EcsPreference: false, expectedExecutor, expectedThreads, Baked: false),
            app.World.GetObjectResource<LaunchPolicy>(LaunchPolicy.Resource));
        Assert.Equal(77u, Convert.ToUInt32(app.World.GetResource(CoreResources.Rng)!["state"]));
        Assert.Equal(0.02f, app.World.GetResource(CoreResources.FixedTime).Step, 3);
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

        // One that failed before its first hash is not the same as the other.
        await File.WriteAllTextAsync(fileB, JsonUtil.ToCompactJson(HeadlessRunner.RunResultToJson(runB with { Ok = false, Hashes = [], WorldHash = null })));
        var error = await Assert.ThrowsAsync<IcicleError>(() => HeadlessRunner.DiffRunFilesAsync(fileA, fileB));
        Assert.Equal("The Run Results cannot be compared, for no frame has a hash in both: the first has some, the second has none and failed.", error.Message);
    }

    [Theory]
    [InlineData(0, 6)]
    [InlineData(3, 3)]
    public async Task ARunThatFailsBetweenTwoHashesIsNotTheSame(int partsAt, int frame)
    {
        // Step 0 is the only one that has a hash in both.
        Task<RunResult> RunAsync(int fails, int parts) => HeadlessRunner.RunHeadlessAsync(new RunOptions
        {
            Launch = new AppLaunchInputs
            {
                GameFactory = _ =>
                {
                    var step = 0;
                    return new PluginDefinition("game.test", register: [SystemDefinition.Define("game.step", ctx =>
                    {
                        step++;
                        if (step == parts) ctx.World.Spawn();
                        if (step == fails) throw new InvalidOperationException("broken");
                    }, on: CoreSchedules.Update, paramsMap: new() { ["world"] = SystemParam.World() })]);
                },
            },
            Frames = 9,
            HashEvery = 10,
        });
        var whole = await RunAsync(fails: 0, parts: 0);
        var failed = await RunAsync(fails: 6, partsAt);
        Assert.Empty(whole.Errors);
        Assert.Equal((3, 5), (failed.ExitCode, failed.Frames));

        var diff = await HeadlessRunner.DiffRunsAsync(whole, failed);

        Assert.Equal(frame, diff.Frame);
        if (partsAt == 0) Assert.Equal("The first run ended at frame 9, the second at frame 5 and failed.", diff.Note);
        else Assert.NotEmpty(diff.Differences!);
        Assert.Null((await HeadlessRunner.DiffRunsAsync(failed, failed)).Frame);
    }

    [Theory]
    [InlineData("frames", "\"four\"")]
    [InlineData("seed", "null")]
    [InlineData("hashes", "[{ \"frame\": 0 }]")]
    [InlineData("inputs", "{ \"mode\": \"play\", \"seed\": 1, \"dt\": 0.1, \"executor\": \"fast\", \"gpu\": \"software\" }")]
    public async Task ARunResultFileWithAWrongValueIsRefusedByItsKey(string key, string value)
    {
        var report = JsonNode.Parse("""{"ok":true,"exitCode":0,"game":"","seed":1,"dt":0.1,"frames":4,"worldHash":null,"hashes":[]}""")!.AsObject();
        report[key] = JsonNode.Parse(value);
        Directory.CreateDirectory(_tempRoot);
        var file = Path.Combine(_tempRoot, "wrong.json");
        await File.WriteAllTextAsync(file, report.ToJsonString());
        var error = await Assert.ThrowsAsync<IcicleError>(() => HeadlessRunner.DiffRunFilesAsync(file, file));
        Assert.Equal(IcicleErrorCodes.InvalidInput, error.Code);
        Assert.Contains($"\"{key}", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PluginLaunchWithoutRootHasNoFilesInEveryEntry(bool appHost)
    {
        var wrapped = false;
        IHostFiles? hostFiles = null;
        var request = new AppLaunchInputs
        {
            GamePlugin = new PluginDefinition("game.only"),
            WrapHost = h => { wrapped = true; hostFiles = h.Files; return h; },
        };

        if (appHost)
        {
            await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
            {
                WatchCode = false,
                RequestFrame = static _ => { },
                Launch = request,
            });
        }
        else
        {
            await using var started = await OpenedLaunch.StartAsync(request);
            Assert.Null(started.Root);
        }

        Assert.True(wrapped);
        Assert.Null(hostFiles);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RelativeSceneWithoutRootIsRefused(bool appHost)
    {
        var request = new AppLaunchInputs
        {
            GamePlugin = new PluginDefinition("game.only"),
            ScenePath = "level.scene",
        };

        var err = await Assert.ThrowsAsync<IcicleError>(async () =>
        {
            if (appHost)
            {
                await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
                {
                    WatchCode = false,
                    RequestFrame = static _ => { },
                    Launch = request,
                });
            }
            else
            {
                await using var started = await OpenedLaunch.StartAsync(request);
            }
        });
        Assert.Equal(IcicleErrorCodes.InvalidInput, err.Code);
        Assert.Contains("\"level.scene\"", err.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task RelativeSceneOfANewAppWithoutRootIsRefused()
    {
        await using var served = await InspectionTransport.ServeInProcessAsync(new NativeAppHostOptions
        {
            WatchCode = false,
            RequestFrame = static _ => { },
            Launch = new AppLaunchInputs { GamePlugin = new PluginDefinition("game.only") },
        });
        var client = new Icicle.Core.Protocol.ProtocolClient(served.Send);

        var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("host.create_app", new JsonObject
        {
            ["appId"] = "aux",
            ["mode"] = "play",
            ["scene"] = "level.scene",
        }));
        Assert.Equal(IcicleErrorCodes.InvalidInput, err.Code);
        Assert.Contains("\"level.scene\"", err.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GameModuleSceneResolvesFromItsFolderInEveryEntry()
    {
        var gameFile = Path.Combine(_tempRoot, "Beside.cs");
        await File.WriteAllTextAsync(gameFile, "public static class Beside {}\n");
        await File.WriteAllTextAsync(
            Path.Combine(_tempRoot, "beside.scene"),
            "format = \"icicle.scene@1\"\n[[entities]]\nid = \"beside\"\n");
        var request = new AppLaunchInputs
        {
            GamePath = gameFile,
            GamePlugin = new PluginDefinition("game.beside"),
            ScenePath = "beside.scene",
        };

        await using (var started = await OpenedLaunch.StartAsync(request))
        {
            Assert.Equal(_tempRoot, started.Root);
            Assert.Equal(1, started.App.World.AliveEntityCount);
        }

        await using (var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            WatchCode = false,
            RequestFrame = static _ => { },
            Launch = request,
        }))
        {
            Assert.Equal(1, host.TryGetApp("main")!.World.AliveEntityCount);
        }

        // A recorded run replays the same Scene.
        var run = await HeadlessRunner.RunHeadlessAsync(new RunOptions { Launch = request, HashEvery = 1 });
        Assert.True(run.Ok, string.Join("; ", run.Errors.Select(e => $"{e.Kind}: {e.Message}")));
        await using var replay = await OpenedLaunch.StartAsync(run.Inputs!.Launch);
        Assert.Equal(1, replay.App.World.AliveEntityCount);
    }

    [Fact]
    public void RoslynGameLoaderResolvesEngineAssembliesFromOutputDirectory()
    {
        var file = Path.Combine(_tempRoot, "MultiRefGame.cs");
        File.WriteAllText(file, """
            using Icicle.Audio;
            using Icicle.Core;
            using Icicle.Gpu;
            using Icicle.Render;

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

        using var rev = GameLoader.LoadFromSource(GameSource.OfFile(file));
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
