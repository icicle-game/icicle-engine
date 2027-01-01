using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Native;

namespace Icicle.Hosts.Tests;

public sealed class NativeHostTests : IDisposable
{
    private readonly string _tempRoot;

    [Fact]
    public void NativeGpuDevice_Dispose_FreesDeviceCallbackHandle()
    {
        var state = DisposeDeviceOwningCallbackHandle();
        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        Assert.False(state.IsAlive, "Disposed device left its callback state rooted by a GCHandle.");
    }

    [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining)]
    private static WeakReference DisposeDeviceOwningCallbackHandle()
    {
        var state = new Icicle.WebGpu.Native.DeviceCallbackState();
        var device = new Icicle.WebGpu.Native.NativeGpuDevice(
            handle: 0,
            adapterHandle: 0,
            callbackState: state,
            callbackGcHandle: GCHandle.Alloc(state),
            queueHandle: 0,
            timestampPeriod: 1.0,
            features: [],
            limits: new GpuLimits(),
            info: new GpuAdapterInfo(),
            label: "callback-handle-test");
        device.Dispose();
        return new WeakReference(state);
    }

    public NativeHostTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-native-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
                Directory.Delete(_tempRoot, recursive: true);
        }
        catch
        {
            // Ignore best-effort temp cleanup errors.
        }
    }

    private string MakeDir(string name)
    {
        var path = Path.Combine(_tempRoot, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static ComponentDefinition DefineCounterComponent() =>
        ComponentDefinition.Define("test.Counter", ComponentSchema.Create(("value", FieldSchema.F32)));

    private static PluginDefinition MakeCounterPlugin(
        string name = "test.game",
        float deltaPerStep = 1f,
        Action? onStep = null,
        string versionTag = "v1",
        Func<float>? delta = null)
    {
        var counter = DefineCounterComponent();
        var stepSys = SystemDefinition.Define(
            "test.tick",
            ctx =>
            {
                onStep?.Invoke();
                foreach (var arch in ctx.World.Archetypes)
                {
                    if (!arch.Has(counter)) continue;
                    foreach (var chunk in arch.Chunks)
                    {
                        foreach (var entity in chunk.Entities)
                        {
                            var cur = (float)ctx.World.Get(entity, counter)!["value"]!;
                            ctx.World.Insert(entity, counter, new Dictionary<string, object?> { ["value"] = cur + (delta?.Invoke() ?? deltaPerStep) });
                        }
                    }
                }
            },
            paramsMap: new() { ["world"] = SystemParam.World() });

        var verMethod = InspectionMethodDefinition.DefineSync(
            "test.version",
            "Returns plugin version tag.",
            InspectionEffect.Read,
            JsonSchemaValidator.EmptyObjectSchema(),
            JsonSchemaValidator.OpenObjectSchema(),
            (_, _) => new JsonObject { ["version"] = versionTag });

        return new PluginDefinition(
            name,
            register: [counter, verMethod],
            build: (app, _) => app.AddSystems(CoreSchedules.Update, [stepSys]));
    }

    private string CreateCsProject(string folderName, string gameCsSource, string? startSceneToml = null,
        string storageId = TestProject.StorageId)
    {
        var dir = TestProject.Write(MakeDir(folderName), gameCsSource, startSceneToml is null ? null : "assets/main.scene", "assets", "src", storageId);
        if (startSceneToml is not null)
            File.WriteAllText(Path.Combine(dir, "assets", "main.scene"), startSceneToml);
        return dir;
    }

    [Fact]
    public void NativeHost_ExposesExpectedCapabilities()
    {
        var host = new NativeHost();
        Assert.Equal("native", host.Name);
        Assert.True(host.SharedMemory);
        Assert.True(host.Threads);
        Assert.True(host.CanBlock);
        Assert.Equal(Math.Max(1, Environment.ProcessorCount), host.CoreBudget);
        Assert.Equal("vulkan", host.GpuBackend);
        Assert.NotNull(host.Now());
    }

    [Fact]
    public async Task NativeHost_WriteImageAsync_WritesOutsideProjectRoot()
    {
        var projRoot = MakeDir("proj-root");
        var outDir = MakeDir("external-out");
        var outPath = Path.Combine(outDir, "shot.png");
        var host = new NativeHost(new NativeHostOptions { Root = projRoot });
        var img = new RgbaImage(1, 1, [255, 128, 64, 255]);

        await host.WriteImageAsync(outPath, img);

        Assert.True(File.Exists(outPath));
        var decoded = PngCodec.Decode(await File.ReadAllBytesAsync(outPath), verifyCrc: true);
        Assert.Equal(1, decoded.Width);
        Assert.Equal(1, decoded.Height);
        Assert.Equal(img.Pixels, decoded.Pixels);
    }

    [Fact]
    public async Task FileAssetSource_AndContentDirectoryPlugin_ReadWriteAndScanIds()
    {
        var root = MakeDir("proj-src");
        Directory.CreateDirectory(Path.Combine(root, "assets"));
        var manifest = new ProjectManifest(ProjectManifest.CurrentFormat, "icicle.script:src/Game.cs", "assets", "src", TestProject.StorageId);

        var mounts = AssetMounts.ProjectMounts(root, manifest);
        Assert.Equal(2, mounts.Count);
        Assert.Equal("icicle.files", mounts[0].Id);
        Assert.Equal("assets/", mounts[0].Prefix);
        Assert.Equal("icicle.code", mounts[1].Id);
        Assert.Equal("src/", mounts[1].Prefix);

        var src = new FileAssetSource(mounts[0]);
        var id = AssetId.CreateRandom();
        var sceneText = $"id = \"{id}\"\nformat = \"icicle.scene@1\"\nentities = []\n";
        await src.WriteAsync("main.scene", Encoding.UTF8.GetBytes(sceneText));

        var listed = await src.ListAsync();
        Assert.Equal(["main.scene"], listed);
        var ids = src.GetIds([AssetSuffixes.Scene]).ToArray();
        Assert.Equal([("main.scene", id)], ids);

        var bakedMounts = AssetMounts.ContentMounts(root, manifest);
        Assert.Equal("icicle.content", bakedMounts[0].Id);
        var bakedDir = Path.Combine(root, "content");
        await ContentPackStore.WritePackAtomicAsync(
            Path.Combine(bakedDir, "base-1796507438000.icpak"),
            new ContentPackWriteRequest
            {
                BuildTimestamp = 1_796_507_438_000L,
                Assets = new Dictionary<string, byte[]> { ["assets/main.scene"] = "base-bytes"u8.ToArray() },
                Ids = new Dictionary<string, string> { ["assets/main.scene"] = id },
            });
        await ContentPackStore.WritePackAtomicAsync(
            Path.Combine(bakedDir, "patch-1796507439000.icpak"),
            new ContentPackWriteRequest
            {
                BuildTimestamp = 1_796_507_439_000L,
                Assets = new Dictionary<string, byte[]> { ["assets/main.scene"] = "baked-bytes"u8.ToArray() },
            });

        await using var app = App.Create(new AppOptions(
            [ContentDirectoryPlugin.Create(bakedMounts)],
            Host: new NativeHost()));
        await app.StartAsync();
        var read = await app.Assets.ReadFileAsync("assets/main.scene");
        Assert.Equal("baked-bytes", Encoding.UTF8.GetString(read));
        Assert.Equal(id, app.Assets.Index.IdOf("assets/main.scene"));
    }

    [Fact]
    public async Task PngAndGoldenCompare_RoundTripAndReportMismatch()
    {
        var pixels = new byte[2 * 2 * 4];
        pixels[0] = 255; pixels[1] = 10; pixels[2] = 20; pixels[3] = 255;
        pixels[4] = 0; pixels[5] = 200; pixels[6] = 50; pixels[7] = 128;
        pixels[8] = 30; pixels[9] = 40; pixels[10] = 240; pixels[11] = 255;
        pixels[12] = 100; pixels[13] = 100; pixels[14] = 100; pixels[15] = 255;
        var img = new RgbaImage(2, 2, pixels);

        var encoded = PngCodec.Encode(img);
        var decoded = PngCodec.Decode(encoded, verifyCrc: true);
        Assert.Equal(2, decoded.Width);
        Assert.Equal(2, decoded.Height);
        Assert.Equal(pixels, decoded.Pixels);

        var badCrc = (byte[])encoded.Clone();
        badCrc[32] ^= 0xFF; // flip IHDR CRC byte
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(badCrc, verifyCrc: true));
        var badIdatCrc = (byte[])encoded.Clone();
        badIdatCrc[^13] ^= 0xFF; // flip IDAT CRC byte right before 12-byte IEND
        Assert.Throws<InvalidDataException>(() => PngCodec.Decode(badIdatCrc, verifyCrc: true));

        var goldenPath = Path.Combine(MakeDir("golden"), "shot.png");
        var missing = await GoldenCompare.ExpectGoldenAsync(img, goldenPath);
        Assert.Equal(GoldenStatus.Missing, missing.Status);
        Assert.True(File.Exists(missing.ActualPath));

        var updated = await GoldenCompare.ExpectGoldenAsync(img, goldenPath, updateGolden: true);
        Assert.Equal(GoldenStatus.Updated, updated.Status);
        Assert.True(File.Exists(goldenPath));

        var matched = await GoldenCompare.ExpectGoldenAsync(img, goldenPath);
        Assert.Equal(GoldenStatus.Match, matched.Status);

        var altered = (byte[])pixels.Clone();
        altered[0] = 0;
        var mismatch = await GoldenCompare.ExpectGoldenAsync(new RgbaImage(2, 2, altered), goldenPath);
        Assert.Equal(GoldenStatus.Mismatch, mismatch.Status);
        Assert.True(mismatch.DiffRatio > 0);
        Assert.True(File.Exists(mismatch.DiffPath));
    }

    [Fact]
    public async Task NativeStorage_KeysDifferingOnlyInEncodedCase_UseFileNamesDistinctIgnoringCase()
    {
        var dir = MakeDir("storage-case");
        var storage = new NativeStorage(dir);
        await storage.SetAsync("aaa", "1");
        await storage.SetAsync("aaG", "2");

        var names = Directory.GetFiles(dir).Select(Path.GetFileName).ToArray();
        Assert.Equal(2, names.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Equal("1", await storage.GetAsync("aaa"));
        Assert.Equal("2", await storage.GetAsync("aaG"));
        Assert.Equal(["aaG", "aaa"], await storage.KeysAsync());
    }

    [Fact]
    public async Task NativeStorage_LongKeys_RoundTripAndListByPrefix()
    {
        var dir = MakeDir("storage-long");
        var storage = new NativeStorage(dir);
        var longA = "slot/" + new string('k', 300);
        var longB = "slot/" + new string('k', 299) + "K";
        await storage.SetAsync(longA, "a:1");
        await storage.SetAsync(longB, "b");
        await storage.SetAsync("other", "x");

        Assert.Equal("a:1", await storage.GetAsync(longA));
        Assert.Equal("b", await storage.GetAsync(longB));
        Assert.Equal([longB, longA], await storage.KeysAsync("slot/"));
        Assert.All(Directory.GetFiles(dir), f => Assert.True(Path.GetFileName(f).Length <= 80));

        await storage.RemoveAsync(longA);
        Assert.Null(await storage.GetAsync(longA));
        Assert.Equal([longB], await storage.KeysAsync("slot/"));
    }

    [Fact]
    public async Task NativeStorage_OnlyOneConditionalWriterWinsAcrossInstances()
    {
        var dir = MakeDir("storage-race");
        HostStorage first = new NativeStorage(dir);
        HostStorage second = new NativeStorage(dir);
        await first.SetAsync("slot", "original");
        var writes = Enumerable.Range(0, 12)
            .Select(i => (i % 2 == 0 ? first : second).TryReplaceAsync("slot", "original", $"new{i}", "previous").AsTask());
        var results = await Task.WhenAll(writes);
        Assert.Single(results, won => won);
        Assert.Equal("original", await first.GetAsync("previous"));
        Assert.Equal($"new{Array.IndexOf(results, true)}", await second.GetAsync("slot"));
        Assert.DoesNotContain(Directory.GetFiles(dir), file => file.EndsWith(".tmp", StringComparison.Ordinal));
    }

    [Fact]
    public async Task NativeStorage_RecoversAfterRestartAndRejectsDowngrades()
    {
        var dir = MakeDir("storage-recovery");
        SaveStore<int> Open(int version) => new(new NativeStorage(dir), "demo", version,
            value => System.Text.Json.Nodes.JsonValue.Create(value), json => json!.GetValue<int>());
        await Open(2).SaveAsync("slot", 14);
        await Open(2).SaveAsync("slot", 21);
        var ex = await Assert.ThrowsAsync<SaveSlotException>(async () => await Open(1).SaveAsync("slot", 5));
        Assert.Equal(SaveFailure.NewerVersion, ex.Failure);
        Assert.Equal(21, (await Open(2).LoadAsync("slot"))!.Data);
        await new NativeStorage(dir).SetAsync("demo:slot", "{");
        Assert.Equal(14, (await Open(2).RestorePreviousAsync("slot"))!.Data);
        Assert.Equal(14, (await Open(2).LoadAsync("slot"))!.Data);
    }

    [Fact]
    public async Task NativeStorage_PersistsKeysAtomically()
    {
        var dir = MakeDir("storage");
        var storage = new NativeStorage(dir);
        Assert.Equal("native-fs", storage.Backend);
        await storage.SetAsync("slot/a:b", "{\"hp\":42}");
        await storage.SetAsync("slot/c", "1");
        await storage.SetAsync("other", "x");

        Assert.Equal("{\"hp\":42}", await storage.GetAsync("slot/a:b"));
        Assert.Equal(["slot/a:b", "slot/c"], await storage.KeysAsync("slot/"));

        await storage.RemoveAsync("slot/a:b");
        Assert.Null(await storage.GetAsync("slot/a:b"));
    }

    [Fact]
    public async Task SharedGpuDevice_RecreatesAfterDeviceLost()
    {
        var created = 0;
        var lostSources = new List<TaskCompletionSource<GpuDeviceLostInfo>>();
        var gpu = new FakeGpu(() =>
        {
            created++;
            var tcs = new TaskCompletionSource<GpuDeviceLostInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
            lostSources.Add(tcs);
            return new FakeGpuDevice(tcs.Task);
        });

        var getDevice = SharedGpuDevice.Create(gpu);
        var d1 = await getDevice();
        var d2 = await getDevice();
        Assert.Same(d1, d2);
        Assert.Equal(1, created);

        lostSources[0].SetResult(new GpuDeviceLostInfo(GpuDeviceLostReason.Unknown, "lost"));
        await Task.Delay(20);

        var d3 = await getDevice();
        Assert.NotSame(d1, d3);
        Assert.Equal(2, created);
    }

    [Fact]
    public async Task SharedGpuDevice_RecreatesWhenAskedBeforeItsLostCallbackRan()
    {
        var lostSources = new List<TaskCompletionSource<GpuDeviceLostInfo>>();
        Func<Task<IGpuDevice>>? getDevice = null;
        Task<IGpuDevice>? askedOnLoss = null;
        var gpu = new FakeGpu(() =>
        {
            var tcs = new TaskCompletionSource<GpuDeviceLostInfo>();
            if (lostSources.Count == 0)
                _ = tcs.Task.ContinueWith(_ => askedOnLoss = getDevice!(), TaskContinuationOptions.ExecuteSynchronously);
            lostSources.Add(tcs);
            return new FakeGpuDevice(tcs.Task);
        });

        getDevice = SharedGpuDevice.Create(gpu);
        var d1 = await getDevice();

        lostSources[0].SetResult(new GpuDeviceLostInfo(GpuDeviceLostReason.Unknown, "lost"));

        Assert.NotNull(askedOnLoss);
        Assert.NotSame(d1, await askedOnLoss);
        Assert.Equal(2, lostSources.Count);
        Assert.Same(await askedOnLoss, await getDevice());
    }

    [Fact]
    public async Task WindowTextures_ReusesLastFrameOnSameDeviceRebuild_AndClearsOnLost()
    {
        var lost = new TaskCompletionSource<GpuDeviceLostInfo>(TaskCreationOptions.RunContinuationsAsynchronously);
        var dev = new FakeGpuDevice(lost.Task);
        var wt = new WindowTextures();
        var target = wt.PresentationTargets("main").GetOrCreate("main");
        target.Resize(64, 32);
        target.Configure(dev);
        var tex1 = target.GetCurrentTexture();
        Assert.Equal(64u, tex1.Width);
        Assert.Equal(32u, tex1.Height);
        Assert.Equal(GpuTextureFormat.Rgba8Unorm, tex1.Format);
        Assert.Same(tex1, wt.Get("main", "main"));

        target.Configure(dev);
        Assert.Same(tex1, wt.Get("main", "main"));

        lost.SetResult(new GpuDeviceLostInfo(GpuDeviceLostReason.Destroyed, "lost"));
        await Task.Delay(20);
        Assert.Null(wt.Get("main", "main"));

        wt.Release("main");
        Assert.Null(wt.Get("main", "main"));
    }

    [Fact]
    public async Task NativeAppHost_StepsGameAppsBeforeEditor_AndOrdersShutdownHooks()
    {
        var order = new List<string>();
        var shutdownEvents = new List<string>();
        Action<double>? scheduled = null;

        var fakeDevice = new FakeGpuDevice(
            new TaskCompletionSource<GpuDeviceLostInfo>().Task,
            onDestroy: () => shutdownEvents.Add("device.destroy"));
        var fakeGpu = new FakeGpu(() => fakeDevice);

        var gamePlugin = MakeCounterPlugin("test.game", onStep: () => order.Add("game"));
        var editorSys = SystemDefinition.Define("test.editor_tick", _ => order.Add("editor"));
        var editorPlugin = new PluginDefinition(
            "test.editor",
            build: (app, _) => app.AddSystems(CoreSchedules.Update, [editorSys]));

        var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = gamePlugin, Gpu = fakeGpu },
            Editor = _ => editorPlugin,
            RequestFrame = cb => scheduled = cb,
            FixedDt = 1.0 / 60.0,
            BeforeDeviceDestroy = () => shutdownEvents.Add("beforeDeviceDestroy"),
            WatchCode = false,
        });

        await host.CreateAsync(new CreateAppRequest { AppId = "play", Mode = AppMode.Play, Paused = false });
        _ = await host.GpuDevice();

        Assert.NotNull(scheduled);
        var tick = scheduled!;
        scheduled = null;
        tick(16.0);

        Assert.Equal(3, order.Count);
        Assert.Equal("game", order[0]);
        Assert.Equal("game", order[1]);
        Assert.Equal("editor", order[2]);

        await host.CloseAsync();
        Assert.Equal(["beforeDeviceDestroy", "device.destroy"], shutdownEvents);
    }

    [Fact]
    public async Task NativeAppHost_IdleEditModeAppAndEditorStepOnlyOnRequest_AndAGameFrameWakesTheEditor()
    {
        var order = new List<string>();
        Action<double>? scheduled = null;
        var gamePlugin = new PluginDefinition(
            "test.game",
            build: (app, _) => app.AddSystems(
                CoreSchedules.PostUpdate,
                [SystemDefinition.Define("test.game_tick", _ => order.Add("game"))]));
        var editorPlugin = new PluginDefinition(
            "test.editor",
            build: (app, _) => app.AddSystems(
                CoreSchedules.Update,
                [SystemDefinition.Define("test.editor_tick", _ => order.Add("editor"))]));

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = gamePlugin, Mode = AppMode.Edit },
            Editor = _ => editorPlugin,
            RequestFrame = cb => scheduled = cb,
            WatchCode = false,
        });

        void RunScheduled(double now)
        {
            var tick = scheduled;
            scheduled = null;
            tick?.Invoke(now);
        }

        RunScheduled(16.0);
        Assert.Equal(["game", "editor"], order);
        for (var i = 1; i <= 10; i++) RunScheduled(16.0 + i * 16.0);
        Assert.Null(scheduled);
        Assert.Equal(2, order.Count);

        await new ProtocolClient(host.Connect("main")).CallAsync("world.spawn_entity", new JsonObject { ["components"] = new JsonObject() });
        RunScheduled(500.0);
        Assert.Equal(["game", "editor", "game", "editor"], order);
        RunScheduled(516.0);
        Assert.Null(scheduled);
        Assert.Equal(4, order.Count);
    }

    [Fact]
    public async Task NativeAppHost_DisposeAppWaitsForTheStepItsTickIsRunning()
    {
        Action<double>? scheduled = null;
        var hold = false;
        var disposed = false;
        var sawDisposedInStep = false;
        using var inStep = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var gamePlugin = new PluginDefinition(
            "test.game",
            build: (app, _) => app.AddSystems(
                CoreSchedules.Update,
                [SystemDefinition.Define("test.held_tick", _ =>
                {
                    if (!Volatile.Read(ref hold)) return;
                    inStep.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                    sawDisposedInStep = Volatile.Read(ref disposed);
                })]),
            disposeSync: (_, _) => Volatile.Write(ref disposed, true));

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = gamePlugin },
            Paused = true,
            RequestFrame = cb => Volatile.Write(ref scheduled, cb),
            WatchCode = false,
        });
        await host.CreateAsync(new CreateAppRequest { AppId = "play" });

        Volatile.Write(ref hold, true);
        var tick = Task.Run(() => Interlocked.Exchange(ref scheduled, null)!(16.0));
        Assert.True(inStep.Wait(TimeSpan.FromSeconds(10)));

        var disposing = Task.Run(() => host.DisposeAppAsync("play"));
        var first = await Task.WhenAny(disposing, Task.Delay(300));
        Assert.NotSame(disposing, first);
        Assert.False(Volatile.Read(ref disposed));

        release.Set();
        await tick.WaitAsync(TimeSpan.FromSeconds(10));
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(sawDisposedInStep);
        Assert.True(Volatile.Read(ref disposed));
    }

    [Fact]
    public async Task NativeAppHost_DisposeAppWaitsForAManualStepRunningOnAnotherThread()
    {
        var hold = false;
        var disposed = false;
        var sawDisposedInStep = false;
        using var inStep = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var gamePlugin = new PluginDefinition(
            "test.game",
            build: (app, _) => app.AddSystems(
                CoreSchedules.Update,
                [SystemDefinition.Define("test.held_tick", _ =>
                {
                    if (!Volatile.Read(ref hold)) return;
                    inStep.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                    sawDisposedInStep = Volatile.Read(ref disposed);
                })]),
            disposeSync: (_, _) => Volatile.Write(ref disposed, true));

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = gamePlugin },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });
        await host.CreateAsync(new CreateAppRequest { AppId = "play", Paused = true });
        var play = new ProtocolClient(host.Connect("play"));

        Volatile.Write(ref hold, true);
        var step = Task.Run(() => play.CallAsync("app.step", new JsonObject()));
        Assert.True(inStep.Wait(TimeSpan.FromSeconds(10)));

        var disposing = Task.Run(() => host.DisposeAppAsync("play"));
        var first = await Task.WhenAny(disposing, Task.Delay(300));
        Assert.NotSame(disposing, first);
        Assert.False(Volatile.Read(ref disposed));

        release.Set();
        await step.WaitAsync(TimeSpan.FromSeconds(10));
        await disposing.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(sawDisposedInStep);
        Assert.True(Volatile.Read(ref disposed));
    }

    [Fact]
    public async Task NativeAppHost_OnlyAnAppAskedToKeepsItsStepsAndARebuildTakesThePresent()
    {
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = MakeCounterPlugin() },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });
        var main = new ProtocolClient(host.Connect("main"));
        await main.CallAsync("world.spawn_entity", new JsonObject { ["components"] = new JsonObject { ["test.Counter"] = new JsonObject { ["value"] = 10 } } });
        await main.CallAsync("host.create_app", new JsonObject { ["appId"] = "play", ["mode"] = "play", ["sceneFrom"] = "main", ["paused"] = true, ["history"] = true });
        Assert.Null(host.TryGetApp("main")!.History);

        var play = new ProtocolClient(host.Connect("play"));
        await play.CallAsync("app.step", new JsonObject { ["frames"] = 5 });
        await play.CallAsync("play.show_step", new JsonObject { ["step"] = 2 });

        async Task<double> ValueAsync()
        {
            var found = await play.CallAsync("world.query", new JsonObject { ["with"] = new JsonArray("test.Counter"), ["select"] = new JsonArray("test.Counter") });
            return found!["entities"]![0]!["components"]!["test.Counter"]!["value"]!.GetValue<double>();
        }
        Assert.Equal(12, await ValueAsync());
        await main.CallAsync("host.rebuild_app", new JsonObject { ["appId"] = "play" });
        Assert.Equal(15, await ValueAsync());

        // The new App has steps of its own to keep, and none of the old one's.
        Assert.Equal(0u, host.TryGetApp("play")!.History!.Last);
    }

    /// <summary>A paused Play App "play" that keeps its Steps, with one Entity whose <c>test.Counter</c> starts at 10.</summary>
    private static async Task<(NativeAppHost Host, ProtocolClient Play)> PlayWithHistoryAsync(PluginDefinition game, Func<string, LentHostOptions>? lend = null)
    {
        var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = game },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
            Lend = lend,
        });
        var main = new ProtocolClient(host.Connect("main"));
        await main.CallAsync("world.spawn_entity", new JsonObject { ["components"] = new JsonObject { ["test.Counter"] = new JsonObject { ["value"] = 10 } } });
        await main.CallAsync("host.create_app", new JsonObject { ["appId"] = "play", ["mode"] = "play", ["sceneFrom"] = "main", ["paused"] = true, ["history"] = true });
        // The Game goes on from the Scene as it was when Play began.
        await main.CallAsync("world.spawn_entity", new JsonObject { ["components"] = new JsonObject { ["test.Counter"] = new JsonObject { ["value"] = 1000 } } });
        return (host, new ProtocolClient(host.Connect("play")));
    }

    private static async Task<double> CounterAsync(ProtocolClient app)
    {
        var found = await app.CallAsync("world.query", new JsonObject { ["with"] = new JsonArray("test.Counter"), ["select"] = new JsonArray("test.Counter") });
        return Assert.Single(found!["entities"]!.AsArray())!["components"]!["test.Counter"]!["value"]!.GetValue<double>();
    }

    [Fact]
    public async Task NativeAppHost_ContinuesFromThePastStepShownInANewApp()
    {
        var (host, play) = await PlayWithHistoryAsync(MakeCounterPlugin());
        await using var closing = host;
        await play.CallAsync("app.step", new JsonObject { ["frames"] = 5 });
        await play.CallAsync("play.show_step", new JsonObject { ["step"] = 2 });
        var before = host.TryGetApp("play")!;

        var made = (await play.CallAsync("host.continue_app", new JsonObject { ["appId"] = "play" }))!;

        Assert.Equal("paused", made["status"]!.GetValue<string>());
        Assert.NotSame(before, host.TryGetApp("play"));
        Assert.Equal(12, await CounterAsync(play));
        var history = host.TryGetApp("play")!.History!;
        Assert.Equal((1u, 2u, null, 2u), (history.First, history.Last, history.Shown, history.ContinuesTo));

        await play.CallAsync("app.step", new JsonObject { ["frames"] = 3 });
        Assert.Equal(15, await CounterAsync(play));

        // And from there again.
        await play.CallAsync("play.show_step", new JsonObject { ["step"] = 1 });
        await play.CallAsync("host.continue_app", new JsonObject { ["appId"] = "play" });
        Assert.Equal(11, await CounterAsync(play));
    }

    [Fact]
    public async Task NativeAppHost_AGameThatComesOutDifferentDoesNotContinue()
    {
        var other = 0;
        var (host, play) = await PlayWithHistoryAsync(MakeCounterPlugin(delta: () => ++other));
        await using var closing = host;
        await play.CallAsync("app.step", new JsonObject { ["frames"] = 5 });
        await play.CallAsync("play.show_step", new JsonObject { ["step"] = 2 });
        var before = host.TryGetApp("play")!;

        var error = await Assert.ThrowsAsync<IcicleError>(() => play.CallAsync("host.continue_app", new JsonObject { ["appId"] = "play" }));

        Assert.Contains("not the same at Step 2,", error.Message);
        Assert.Same(before, host.TryGetApp("play"));
        Assert.Equal(13, await CounterAsync(play));
        Assert.Equal((2u, null), (before.History!.Shown, before.History.Continuing));
        await play.CallAsync("play.show_step", new JsonObject { ["step"] = null });
        Assert.Equal(25, await CounterAsync(play));
    }

    [Fact]
    public async Task NativeAppHost_ShowingAnotherStepOrStoppingEndsTheRunThatWasToContinue()
    {
        Action? onStep = null;
        var (host, play) = await PlayWithHistoryAsync(MakeCounterPlugin(onStep: () => onStep?.Invoke()));
        await using var closing = host;
        await play.CallAsync("app.step", new JsonObject { ["frames"] = 5 });
        await play.CallAsync("play.show_step", new JsonObject { ["step"] = 4 });
        var before = host.TryGetApp("play")!;
        uint? seen = null;
        var steps = 0;
        onStep = () =>
        {
            if (++steps != 3) return;
            seen = before.History!.Continuing;
            before.History.Show(3);
        };

        var error = await Assert.ThrowsAsync<IcicleError>(() => play.CallAsync("host.continue_app", new JsonObject { ["appId"] = "play" }));

        Assert.Equal(IcicleErrorCodes.Conflict, error.Code);
        Assert.Contains("no longer shows Step 4", error.Message);
        Assert.Equal((3, 2u), (steps, seen));
        Assert.Same(before, host.TryGetApp("play"));
        Assert.Equal(13, await CounterAsync(play));

        steps = 0;
        Task? stopped = null;
        onStep = () =>
        {
            if (++steps == 2) stopped = host.DisposeAppAsync("play");
        };
        await Assert.ThrowsAnyAsync<IcicleError>(() => host.ContinueAsync("play"));
        await stopped!;
        Assert.Null(host.TryGetApp("play"));
        Assert.Equal(2, steps);
    }

    [Fact]
    public async Task NativeAppHost_AGameThatPlaysAgainGetsNoInputAndIsNotHeardAndSavesNothing()
    {
        var input = new QueuedInput();
        var audio = new CountingAudio();
        var saves = new MemoryStorage();
        HostStorage? saveTo = null;
        IHostInput? locks = null;
        IHostAudio? heard = null;
        var again = false;
        var game = MakeCounterPlugin("test.counter", onStep: () =>
        {
            locks!.SetPointerLock("main", true);
            if (!again) return;
            Assert.False(heard!.Heard);
            Assert.IsType<IcicleError>(saveTo!.SetAsync("slot", "again").AsTask().Exception?.InnerException);
        });
        var capture = new PluginDefinition("test.game", requires: [HostInputPlugin.Instance, game], startSync: (ctx, _) =>
            (saveTo, locks, heard) = (ctx.Host.Storage, ctx.Host.Input, ctx.Host.Audio));
        var (host, play) = await PlayWithHistoryAsync(
            capture,
            _ => new LentHostOptions { Input = input, Audio = audio, Storage = saves });
        await using var closing = host;
        await play.CallAsync("app.step", new JsonObject { ["frames"] = 3 });
        await play.CallAsync("play.show_step", new JsonObject { ["step"] = 2 });
        input.Locks.Clear();
        input.Waiting = [new KeyInputEvent("main", KeyPhase.Down, "KeyA", "a")];
        again = true;

        await play.CallAsync("host.continue_app", new JsonObject { ["appId"] = "play" });

        again = false;
        // The last word only, once the App is the one that the player has.
        Assert.Equal([true], input.Locks);
        Assert.Single(input.Waiting);
        Assert.True(heard!.Heard);
        Assert.False(audio.Disposed);
        Assert.Null(await saves.GetAsync("slot"));

        await saveTo!.SetAsync("slot", "first");
        await play.CallAsync("app.step", new JsonObject { ["frames"] = 2 });
        Assert.Empty(input.Waiting);
        var history = host.TryGetApp("play")!.History!;
        Assert.Equal((new MissedChange(1, "save", "slot"), 1u), (history.Missing, history.ContinuesTo));
    }

    // The Editor makes the Scene heard while its game starts: both number their clips and voices from the same start.
    [Fact]
    public void AppsThatShareAnOutputDoNotTouchEachOthersSounds()
    {
        var output = new CountingAudio();
        IHostAudio Lent() => new PlayerSide(open: true).Of(new LentHostOptions { Audio = output }).Audio!;
        var (editor, game) = (Lent(), Lent());
        var mix = new AudioVoiceMix(1f, 1f, 0f, 20_000f, 1f, Loop: true, Spatial: false);
        foreach (var app in new[] { editor, game })
        {
            app.LoadClip(1, [1], AudioFormat.Wav);
            app.PlayVoice(1, 1, 0f, in mix);
        }
        Assert.Equal((2, 2), (output.Clips.Count, output.Voices.Count));

        game.UpdateVoices([new AudioVoiceChange(1, mix with { Left = 0.5f }), new AudioVoiceChange(9, mix)]);
        Assert.Equal([1f, 0.5f], output.Voices.Values.Select(static voice => voice.Mix.Left));

        // Nobody else gets rid of what an App leaves behind.
        editor.StopVoice(1);
        editor.UnloadClip(1);
        Assert.Equal(0.5f, Assert.Single(output.Voices).Value.Mix.Left);
        Assert.Equal(Assert.Single(output.Clips), Assert.Single(output.Voices).Value.Clip);
        game.Dispose();
        Assert.Empty(output.Voices);
        Assert.Empty(output.Clips);
        Assert.False(output.Disposed);
    }

    private sealed class QueuedInput : IHostInput
    {
        public List<bool> Locks { get; } = [];
        public IReadOnlyList<HostInputEvent> Waiting { get; set; } = [];
        public IReadOnlyList<HostInputEvent> Drain()
        {
            var all = Waiting;
            Waiting = [];
            return all;
        }
        public void SetPointerLock(string window, bool locked) => Locks.Add(locked);
    }

    internal sealed class CountingAudio : IHostAudio
    {
        public bool Disposed { get; private set; }
        public HashSet<int> Clips { get; } = [];
        public Dictionary<int, (int Clip, AudioVoiceMix Mix)> Voices { get; } = [];
        public string Backend => "counting";
        public AudioBackendState State => AudioBackendState.Running;
        public int SampleRate => 48000;
        public void LoadClip(int clipId, ReadOnlySpan<byte> bytes, AudioFormat format) => Clips.Add(clipId);
        public void UnloadClip(int clipId) => Clips.Remove(clipId);
        public void PlayVoice(int voiceId, int clipId, float offset, in AudioVoiceMix mix) => Voices[voiceId] = (clipId, mix);
        public void UpdateVoices(ReadOnlySpan<AudioVoiceChange> changes)
        {
            foreach (var (voice, mix) in changes) Voices[voice] = Voices[voice] with { Mix = mix };
        }
        public void SetRoom(int room, float[] left, float[] right) { }
        public void SetOutput(in AudioOutput output) { }
        public void StopVoice(int voiceId) => Voices.Remove(voiceId);
        public void Dispose() => Disposed = true;
    }

    [Fact]
    public async Task NativeAppHost_AppsChangedListenerThatWaitsOnAnotherThreadReadingTheHostDoesNotDeadlock()
    {
        NativeAppHost? host = null;
        var otherThreadReadApps = new List<bool>();
        host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = MakeCounterPlugin() },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
            // Like a desktop host handing the new App list to its window thread and waiting for it.
            OnAppsChanged = () =>
            {
                if (host is not null)
                    otherThreadReadApps.Add(Task.Run(() => host.Apps()).Wait(TimeSpan.FromSeconds(5)));
            },
        });
        await using var closing = host;

        await host.CreateAsync(new CreateAppRequest { AppId = "play", Paused = true });

        Assert.NotEmpty(otherThreadReadApps);
        Assert.All(otherThreadReadApps, Assert.True);
    }

    [Fact]
    public async Task NativeAppHost_CreateSceneFrom_MutuallyExclusiveWithScene_AndHostOnlyFallback()
    {
        var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = MakeCounterPlugin() },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });
        await using var closing = host;

        var notifications = new List<string>();
        var mainSend = host.Connect("main", new AppConnectOptions(Notify: notifications.Add));
        var mainClient = new ProtocolClient(mainSend);

        await mainClient.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "spawn",
                ["sceneId"] = "hero",
                ["components"] = new JsonObject { ["test.Counter"] = new JsonObject { ["value"] = 10 } },
            }));

        // scene + sceneFrom must fail with invalid_params.
        var bad = await Assert.ThrowsAsync<IcicleError>(() =>
            host.CreateAsync(new CreateAppRequest { AppId = "bad", ScenePath = "a.scene", SceneFrom = "main" }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, bad.Code);

        // Clone world from main into play.
        var playInfo = await host.CreateAsync(new CreateAppRequest { AppId = "play", SceneFrom = "main", Paused = true });
        Assert.Equal("play", playInfo.AppId);
        Assert.Contains(notifications, n => n.Contains("host.apps_changed", StringComparison.Ordinal));

        var playClient = new ProtocolClient(host.Connect("play"));
        var saved = (await playClient.SaveSceneAsync())!.AsObject();
        var entities = saved["scene"]!["entities"]!.AsArray();
        Assert.Single(entities);
        Assert.Equal(10.0, entities[0]!["components"]!["test.Counter"]!["value"]!.GetValue<double>(), 3);

        // Dispose play and verify host-only fallback still serves host.apps & rpc.discover.
        await host.DisposeAppAsync("play");
        var apps = (await playClient.CallAsync("host.apps"))!.AsArray();
        Assert.Single(apps);
        var discover = (await playClient.DiscoverAsync())!.AsObject();
        Assert.NotNull(discover["methods"]);
        var missingErr = await Assert.ThrowsAsync<IcicleError>(() => playClient.AppInfoAsync());
        Assert.Equal(IcicleErrorCodes.MethodNotFound, missingErr.Code);
    }

    [Fact]
    public async Task NativeAppHost_SceneFromARunningAppIsTakenBetweenItsSteps()
    {
        using var inStep = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var hold = false;
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs
            {
                GamePlugin = MakeCounterPlugin(onStep: () =>
                {
                    if (!Volatile.Read(ref hold)) return;
                    Volatile.Write(ref hold, false);
                    inStep.Set();
                    release.Wait(TimeSpan.FromSeconds(10));
                }),
            },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });
        var main = new ProtocolClient(host.Connect("main"));
        await main.ApplyWorldOpsAsync(CounterEntity("hero", 10));

        Volatile.Write(ref hold, true);
        var step = Task.Run(() => main.CallAsync("app.step", new JsonObject()));
        Assert.True(inStep.Wait(TimeSpan.FromSeconds(10)));
        var creating = host.CreateAsync(new CreateAppRequest { AppId = "play", SceneFrom = "main", Paused = true });
        var createdInStep = await Task.WhenAny(creating, Task.Delay(300)) == creating;
        release.Set();
        await step.WaitAsync(TimeSpan.FromSeconds(10));
        await creating.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(createdInStep, "the Scene was read while a Step ran");
        Assert.Equal(11.0, await CounterValueAsync(new ProtocolClient(host.Connect("play"))));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeAppHost_AnAppBeingRebuiltDoesNotStepPastTheSnapshotItsNextBuildGot(bool fails)
    {
        Action? onLoad = null;
        // Decoded while the next build loads the snapshot.
        var probe = ComponentDefinition.DefineObject<string>("test.Probe", serializer: new ValueSerializer<string>(
            static value => value,
            json =>
            {
                onLoad?.Invoke();
                return json!.GetValue<string>();
            }));
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs
            {
                GameFactory = _ => new PluginDefinition("test.probed", register: [probe], requires: [MakeCounterPlugin()]),
            },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });
        var main = new ProtocolClient(host.Connect("main"));
        await main.ApplyWorldOpsAsync(CounterEntity("unit", 7));
        await main.ApplyWorldOpsAsync(new JsonArray(new JsonObject
        {
            ["op"] = "spawn",
            ["sceneId"] = "probe",
            ["components"] = new JsonObject { ["test.Probe"] = "x" },
        }));

        Exception? stepped = null;
        onLoad = () =>
        {
            onLoad = null;
            stepped = Record.Exception(() => main.CallAsync("app.step").GetAwaiter().GetResult());
            if (fails) throw new InvalidOperationException("the next build cannot load it");
        };
        var error = await Record.ExceptionAsync(() => host.RebuildAsync("main"));

        Assert.Equal(IcicleErrorCodes.BadState, Assert.IsType<IcicleError>(stepped).Code);
        Assert.Equal(fails, error is not null);
        Assert.Equal(7.0, await CounterValueAsync(main));
        // Whichever build runs now steps again.
        await main.CallAsync("app.step");
        Assert.Equal(8.0, await CounterValueAsync(main));
    }

    private static JsonArray CounterEntity(string id, double value) => new(new JsonObject
    {
        ["op"] = "spawn",
        ["sceneId"] = id,
        ["components"] = new JsonObject { ["test.Counter"] = new JsonObject { ["value"] = value } },
    });

    private static async Task<double> CounterValueAsync(ProtocolClient client)
    {
        var saved = (await client.SaveSceneAsync())!.AsObject();
        return saved["scene"]!["entities"]!.AsArray()
            .Select(static e => e!["components"]!["test.Counter"]).Single(static c => c is not null)!["value"]!.GetValue<double>();
    }

    [Fact]
    public async Task NativeAppHost_Rebuild_PreservesSceneAndPaused_RejectsEditor_AndKeepsOldOnFailure()
    {
        var shouldFail = false;
        var version = 1;
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs
            {
                GameFactory = _ =>
                {
                    if (shouldFail) throw new InvalidOperationException("broken factory");
                    return MakeCounterPlugin(deltaPerStep: version == 1 ? 1f : 5f, versionTag: $"v{version}");
                },
            },
            Editor = _ => new PluginDefinition("test.editor"),
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });

        var editorErr = await Assert.ThrowsAsync<IcicleError>(() => host.RebuildAsync("editor"));
        Assert.Equal(IcicleErrorCodes.BadState, editorErr.Code);

        var client = new ProtocolClient(host.Connect("main"));
        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "spawn",
                ["sceneId"] = "unit",
                ["components"] = new JsonObject { ["test.Counter"] = new JsonObject { ["value"] = 7 } },
            }));
        var beforeInfo = (await client.AppInfoAsync())!.AsObject();
        var oldInstance = beforeInfo["instance"]!.GetValue<string>();

        // Failed rebuild must keep the old App running and record lastError.
        shouldFail = true;
        var failErr = await Assert.ThrowsAsync<IcicleError>(() => host.RebuildAsync("main"));
        Assert.Equal(IcicleErrorCodes.MethodFailed, failErr.Code);
        var afterFailApp = host.Apps().Single(a => a.AppId == "main");
        Assert.Equal(oldInstance, afterFailApp.Instance);
        Assert.Equal(1, afterFailApp.Generation);
        Assert.Contains("broken factory", afterFailApp.LastError);

        // Successful rebuild bumps generation, changes instance, preserves scene and paused state.
        shouldFail = false;
        version = 2;
        var rebuilt = await host.RebuildAsync("main");
        Assert.Equal(2, rebuilt.Generation);
        Assert.Equal("paused", rebuilt.Status);
        Assert.NotEqual(oldInstance, rebuilt.Instance);
        Assert.Null(rebuilt.LastError);

        // Existing dynamic Connect() client automatically routes to the rebuilt instance.
        var verResp = (await client.CallAsync("test.version"))!.AsObject();
        Assert.Equal("v2", verResp["version"]!.GetValue<string>());
        await client.CallAsync("app.step", new JsonObject { ["frames"] = 1 });
        var saved = (await client.SaveSceneAsync())!.AsObject();
        var val = saved["scene"]!["entities"]![0]!["components"]!["test.Counter"]!["value"]!.GetValue<double>();
        Assert.Equal(12.0, val, 3);
    }

    [Fact]
    public async Task APausedEditAppDrawsOnRequestFromItsStartAndAfterARebuild()
    {
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = new PluginDefinition("game"), Mode = AppMode.Edit },
            Paused = true,
        });
        Assert.True(host.TryGetApp("main")!.Redraw());
        await host.RebuildAsync("main");
        Assert.True(host.TryGetApp("main")!.Redraw());
    }

    [Fact]
    public void RoslynGameLoader_ExposesJsonWarningsOnSuccessfulCompilation()
    {
        var dir = MakeDir("json-warning");
        var file = Path.Combine(dir, "Game.cs");
        File.WriteAllText(file, """
            using System.Text.Json.Serialization;
            using Icicle.Core;
            [JsonSerializable(typeof(Demo.A))]
            [JsonSerializable(typeof(Other.A))]
            internal partial class GameJson : JsonSerializerContext { }
            namespace Demo { public record A(int Points); }
            namespace Other { public record A(int Level); }
            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.warning");
            }
            """);
        using var revision = RoslynGameLoader.Load(GameSource.OfFile(file), revision: 1);
        Assert.Contains(revision.GeneratorWarnings, warning => warning.Contains("SYSLIB1031") && warning.Contains("Game.cs"));
    }

    [Fact]
    public void RoslynGameLoader_RunsJsonAndComponentGeneratorsAcrossFailedReload()
    {
        var dir = MakeDir("json-generator");
        var file = Path.Combine(dir, "Game.cs");
        const string source = """
            using Icicle.Core;
            using System.Text.Json;
            using System.Text.Json.Serialization;

            [IcicleComponent("game.Player")]
            public partial struct Player
            {
                public int Level;
            }

            public record Progress(int Level);
            [JsonSerializable(typeof(Progress))]
            internal partial class GameJson : JsonSerializerContext { }

            public static class Game
            {
                public static IPlugin CreatePlugin()
                {
                    var info = GameJson.Default.Progress;
                    var json = System.Text.Json.Nodes.JsonValue.Create(new Progress(7), info)!.ToJsonString();
                    if (json != "{\"Level\":7}") throw new System.InvalidOperationException(json);
                    var loaded = JsonDocument.Parse(json).RootElement.Deserialize(info)!;
                    return new PluginDefinition("game.progress" + loaded.Level, register: [Player.Definition]);
                }
            }
            """;
        File.WriteAllText(file, source);
        using var first = RoslynGameLoader.Load(GameSource.OfFile(file), revision: 1);
        Assert.Equal("game.progress7", first.Plugin.Name);
        File.WriteAllText(file, source.Replace("partial class GameJson", "class GameJson"));
        var diagnostic = Assert.Throws<IcicleError>(() => RoslynGameLoader.Load(GameSource.OfFile(file), revision: 2));
        Assert.Contains("SYSLIB1032", diagnostic.Message);
        File.WriteAllText(file, source.Replace("7", "19"));
        using var last = RoslynGameLoader.Load(GameSource.OfFile(file), revision: 3);
        Assert.Equal("game.progress19", last.Plugin.Name);
        Assert.Equal("game.progress7", first.Plugin.Name);
    }

    [Fact]
    public async Task RoslynGameLoader_RunsIcicleComponentGeneratorAndReusesCachedSyntaxTrees()
    {
        var dir = Path.Combine(_tempRoot, "roslyn-gen");
        Directory.CreateDirectory(dir);
        var file = Path.Combine(dir, "Game.cs");
        File.WriteAllText(file, """
            using System.Numerics;
            using Icicle.Core;

            [IcicleComponent("game.Unit")]
            public partial struct DemoUnit
            {
                public float Speed = 3.5f;
                public Vector3 Heading;
            }

            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition(
                    "game.roslyn_gen",
                    register: [DemoUnit.Definition]);
            }
            """);

        using var rev1 = RoslynGameLoader.Load(GameSource.OfFile(file), revision: 1);
        using var rev2 = RoslynGameLoader.Load(GameSource.OfFile(file), revision: 2);
        Assert.Equal("game.roslyn_gen", rev1.Plugin.Name);
        Assert.Equal("game.roslyn_gen", rev2.Plugin.Name);
        await using var app = App.Create(new AppOptions([PluginRef.From(rev2.Plugin)]));
        var unit = Assert.Single(app.Registry.GetEntries(ComponentDefinition.Kind), static e => e.Value.Id == "game.Unit").Value;
        Assert.Equal(3.5, unit.Schema.ToJsonSchema("game.Unit")["properties"]!["speed"]!["default"]!.GetValue<double>());
    }

    [Theory]
    [InlineData("public float Speed { get; set; }", "ICICLE006", "Speed")]
    [InlineData("public float Speed; public int Level { get; init; }", "ICICLE006", "Level")]
    [InlineData("public Gait Gait; public enum Gait { Walk = 1, Run = 2 }", "ICICLE007", "Gait")]
    [InlineData("public string Name;", "ICICLE002", "Name")]
    [InlineData("public readonly float Speed;", "ICICLE008", "Speed")]
    [InlineData("public required float Speed;", "ICICLE008", "Speed")]
    [InlineData("public Entity Target; public float Far; public Unit(float far) => Far = far;", "ICICLE008", "Target")]
    [InlineData("public Entity Target; public float Far; public Unit() => Far = 2f;", "ICICLE008", "Target")]
    public void RoslynGameLoader_ReportsWhatAComponentStructCannotDeclare(string member, string id, string name)
    {
        var dir = MakeDir("component-diagnostics");
        var file = Path.Combine(dir, "Game.cs");
        File.WriteAllText(file, $$"""
            using System.Numerics;
            using Icicle.Core;

            [IcicleComponent("game.Unit")]
            public partial struct Unit { {{member}} }

            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.unit", register: [Unit.Definition]);
            }
            """);

        var error = Assert.Throws<IcicleError>(() => RoslynGameLoader.Load(GameSource.OfFile(file), revision: 1));

        Assert.Contains(id, error.Message);
        Assert.Contains($"'{name}'", error.Message);
    }

    [Theory]
    [InlineData("[IcicleField(Color = true)] public float Tint;", "Game.cs(5,", "'Tint' of 'Unit' is no Vector3 or Vector4, so it cannot be a color")]
    [InlineData("[IcicleField(Required = true)] public AssetHandle Model;", "Game.cs(5,", "'Model' of 'Unit' is Required, which only the Asset of a Message can be")]
    [InlineData("[IcicleField(Rotation = true)] public Vector3 Turn;", "Game.cs(5,", "'Turn' of 'Unit' is no Quaternion, so it cannot be a rotation")]
    [InlineData("[IcicleField(Slider = new[] { 5d })] public float Speed;", "Game.cs(5,", "'Speed' of 'Unit' has a Slider of 1 numbers, which takes the least, the greatest and, when it has one, the step")]
    [InlineData("public FixedString32 Name = \"a name of more than thirty-two bytes\";", "Game.cs(5,", "'Name' of 'Unit' has a text of 36 bytes, which is longer than its 32")]
    [InlineData("public Pace Gait = (Pace)7; public enum Pace { Walk, Run }", "\"gait\" of \"game.Unit\"", "7 is not one of walk, run.")]
    [InlineData("[IcicleField(Min = 1, Max = 3)] public float Speed = 5f;", "\"game.Unit\"", "the default 5 is above the Max 3 of \"speed\".")]
    [InlineData("[IcicleField(Min = 1)] public Vector2 Size = new(2f, 0.5f);", "\"game.Unit\"", "the default 0.5 is below the Min 1 of \"size\".")]
    public void RoslynGameLoader_NamesTheFieldWhoseDefinitionIsWrong(string member, string where, string why)
    {
        var file = Path.Combine(MakeDir("component-fields"), "Game.cs");
        File.WriteAllText(file, $$"""
            using System.Numerics;
            using Icicle.Core;

            [IcicleComponent("game.Unit")]
            public partial struct Unit { {{member}} public Unit() { } }

            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.unit", register: [Unit.Definition]);
            }
            """);

        var error = Assert.Throws<IcicleError>(() => RoslynGameLoader.Load(GameSource.OfFile(file), revision: 1));

        Assert.Contains(where, error.Message);
        Assert.Contains(why, error.Message);
        Assert.DoesNotContain(".g.cs", error.Message);
    }

    [Fact]
    public void RoslynGameLoader_NamesWhatAComponentRequiresThatIsNone()
    {
        var file = Path.Combine(MakeDir("component-requires"), "Game.cs");
        File.WriteAllText(file, """
            using Icicle.Core;

            [IcicleComponent("game.Unit", Requires = [typeof(Transform), typeof(Body), typeof(string)])]
            public partial struct Unit;

            [IcicleComponent("game.Body")]
            public partial struct Body;

            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.unit", register: [Unit.Definition, Body.Definition]);
            }
            """);

        var error = Assert.Throws<IcicleError>(() => RoslynGameLoader.Load(GameSource.OfFile(file), revision: 1));

        Assert.Contains("'Unit' requires 'string', which is no Component", Assert.Single(error.Message.Split('\n')[1..]));
    }

    [Theory]
    [InlineData("[IcicleComponent(\"game.Unit\")] public partial struct Unit(float speed) { public float Speed = speed; }")]
    [InlineData("[IcicleMessage(\"game.Unit\")] public partial record struct Unit(float Speed);")]
    [InlineData("[IcicleComponent(\"game.Unit\")] public partial struct Unit<T> { public float Speed; }")]
    [InlineData("public static partial class Of<T> { [IcicleComponent(\"game.Unit\")] public partial struct Unit { public float Speed; } }")]
    [InlineData("[IcicleResource(\"game.Unit\")] file partial struct Unit { public float Speed; }")]
    public void RoslynGameLoader_NamesTheStructThatCannotBeExtended(string unit)
    {
        var file = Path.Combine(MakeDir("component-shapes"), "Game.cs");
        File.WriteAllText(file, $$"""
            using Icicle.Core;

            {{unit}}

            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.unit");
            }
            """);

        var error = Assert.Throws<IcicleError>(() => RoslynGameLoader.Load(GameSource.OfFile(file), revision: 1));

        Assert.Contains("Game.cs(3,", error.Message);
        Assert.Contains("error ICICLE008: 'Unit' ", Assert.Single(error.Message.Split('\n')[1..]));
    }

    [Fact]
    public async Task RoslynGameLoader_TakesNamesThatAreKeywords()
    {
        var file = Path.Combine(MakeDir("component-keywords"), "Game.cs");
        File.WriteAllText(file, """
            using Icicle.Core;

            namespace @event
            {
                [IcicleComponent("game.Unit")]
                public partial struct @class
                {
                    public Entity @base;
                    public bool @lock = true;
                }
            }

            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.unit", register: [@event.@class.Definition]);
            }
            """);

        using var loaded = RoslynGameLoader.Load(GameSource.OfFile(file), revision: 1);
        await using var app = App.Create(new AppOptions([PluginRef.From(loaded.Plugin)]));

        var fields = app.Registry.GetEntries(ComponentDefinition.Kind).Single(static e => e.Id == "game.Unit").Value.Schema.Fields;
        Assert.Equal(["base", "lock"], fields.Select(static f => f.Name));
    }

    [Fact]
    public void RoslynGameLoader_SaysWhyAStaticFieldOfTheGameFailed()
    {
        var file = Path.Combine(MakeDir("static-failure"), "Game.cs");
        File.WriteAllText(file, """
            using Icicle.Core;

            public static class Game
            {
                private static readonly float Speed = float.Parse("fast");

                public static IPlugin CreatePlugin() => new PluginDefinition("game" + Speed);
            }
            """);

        var error = Assert.Throws<IcicleError>(() => RoslynGameLoader.Load(GameSource.OfFile(file), revision: 1));

        Assert.EndsWith("The input string 'fast' was not in a correct format.", error.Message);
    }

    [Fact]
    public async Task RoslynGameLoader_HotReloadsV1ToV2_AndRecoversFromCompileError()
    {
        const string sourceV1 = """
            using System.Collections.Generic;
            using System.Text.Json.Nodes;
            using Icicle.Core;
            using Icicle.Core.Protocol;

            public static class Game
            {
                public static IPlugin CreatePlugin()
                {
                    var counter = ComponentDefinition.Define(
                        "demo.Score",
                        ComponentSchema.Create(("points", FieldSchema.F32)));
                    var sys = SystemDefinition.Define("demo.add", ctx =>
                    {
                        foreach (var arch in ctx.World.Archetypes)
                        {
                            if (!arch.Has(counter)) continue;
                            foreach (var chunk in arch.Chunks)
                            {
                                foreach (var e in chunk.Entities)
                                {
                                    var cur = (float)ctx.World.Get(e, counter)!["points"]!;
                                    ctx.World.Insert(e, counter, new Dictionary<string, object?> { ["points"] = cur + 1f });
                                }
                            }
                        }
                    }, paramsMap: new() { ["world"] = SystemParam.World() });
                    var ver = InspectionMethodDefinition.DefineSync(
                        "demo.ver", "version", InspectionEffect.Read,
                        JsonSchemaValidator.EmptyObjectSchema(), JsonSchemaValidator.OpenObjectSchema(),
                        (_, _) => new JsonObject { ["tag"] = "v1" });
                    return new PluginDefinition("demo.game", register: [counter, ver],
                        build: (app, _) => app.AddSystems(CoreSchedules.Update, [sys]));
                }
            }
            """;

        var projectDir = CreateCsProject("roslyn-proj", sourceV1);
        var gameFile = Path.Combine(projectDir, "src", "Game.cs");

        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = projectDir },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = true,
        });

        var client = new ProtocolClient(host.Connect("main"));
        Assert.Equal("v1", (await client.CallAsync("demo.ver"))!["tag"]!.GetValue<string>());

        await client.ApplyWorldOpsAsync(new JsonArray(
            new JsonObject
            {
                ["op"] = "spawn",
                ["sceneId"] = "player",
                ["components"] = new JsonObject { ["demo.Score"] = new JsonObject { ["points"] = 10 } },
            }));
        await client.CallAsync("app.step", new JsonObject { ["frames"] = 1 });
        var ptsV1 = (await client.SaveSceneAsync())!["scene"]!["entities"]![0]!["components"]!["demo.Score"]!["points"]!.GetValue<double>();
        Assert.Equal(11.0, ptsV1, 3);

        // Introduce compile error -> RebuildAsync fails cleanly and preserves v1.
        await File.WriteAllTextAsync(gameFile, "public static class Game { THIS IS BROKEN ");
        var compileFail = await Assert.ThrowsAsync<IcicleError>(() => host.RebuildAsync("main"));
        Assert.Equal(IcicleErrorCodes.MethodFailed, compileFail.Code);
        Assert.Equal("v1", (await client.CallAsync("demo.ver"))!["tag"]!.GetValue<string>());

        // Write v2 (+10 per step, tag = "v2") and trigger CodeWatcher poll -> settle.
        var sourceV2 = sourceV1.Replace("cur + 1f", "cur + 10f").Replace("\"v1\"", "\"v2\"");
        await File.WriteAllTextAsync(gameFile, sourceV2);
        File.SetLastWriteTimeUtc(gameFile, DateTime.UtcNow.AddSeconds(2));
        host.PollCodeChanges(); // detects modification
        host.PollCodeChanges(); // settles
        Assert.True(host.Apps().Single(a => a.AppId == "main").CodeChanges >= 1);

        var rebuilt = await host.RebuildAsync("main");
        Assert.Equal(2, rebuilt.Generation);
        Assert.Equal("v2", (await client.CallAsync("demo.ver"))!["tag"]!.GetValue<string>());

        await client.CallAsync("app.step", new JsonObject { ["frames"] = 1 });
        var ptsV2 = (await client.SaveSceneAsync())!["scene"]!["entities"]![0]!["components"]!["demo.Score"]!["points"]!.GetValue<double>();
        Assert.Equal(21.0, ptsV2, 3);
    }

    [Fact]
    public async Task CodeWatcher_UsesFileSystemWatcherDebounceAndFileStampStruct()
    {
        var dir = Path.Combine(_tempRoot, $"cw-{Guid.NewGuid():N}");
        var sub = Path.Combine(dir, "sub");
        Directory.CreateDirectory(sub);
        var fileA = Path.Combine(dir, "A.cs");
        var fileB = Path.Combine(sub, "B.cs");
        await File.WriteAllTextAsync(fileA, "class A {}");
        await File.WriteAllTextAsync(fileB, "class B {}");

        var tracker = new CodeRevisionTracker();
        var rev = tracker.NextRevision();
        var loaded = new LoadedCode(rev);
        var notified = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        // Huge idleMs verifies FileSystemWatcher wakes up debounced detection without waiting on idle polling.
        using var watcher = new CodeWatcher(
            tracker,
            () => [loaded],
            () => notified.TrySetResult(),
            idleMs: 60_000,
            settleMs: 50);

        tracker.Record(rev, new GameSource(dir, fileA));

        await File.WriteAllTextAsync(fileB, "class B { public int X; }");
        await notified.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(loaded.Changes >= 1);

        // Synchronous PollOnce still detects -> settles deterministically.
        var before = loaded.Changes;
        await File.WriteAllTextAsync(fileA, "class A { public int Y; }");
        File.SetLastWriteTimeUtc(fileA, DateTime.UtcNow.AddSeconds(5));
        watcher.PollOnce();
        watcher.PollOnce();
        Assert.True(loaded.Changes > before);

        // A new file is a change, and so is a removed one.
        before = loaded.Changes;
        var added = Path.Combine(sub, "C.cs");
        await File.WriteAllTextAsync(added, "class C {}");
        watcher.PollOnce();
        watcher.PollOnce();
        Assert.True(loaded.Changes > before);
        before = loaded.Changes;
        File.Delete(added);
        watcher.PollOnce();
        watcher.PollOnce();
        Assert.True(loaded.Changes > before);
    }

    [Fact]
    public async Task SwitchingProjectsInOneHostReopensTheRightPlayerStorage()
    {
        string MakeProject(string folder, string id)
        {
            return CreateCsProject(folder, """
                using Icicle.Core;
                public static class Game { public static IPlugin CreatePlugin() => new PluginDefinition("demo.game"); }
                """, storageId: id);
        }
        var first = MakeProject("one", "11111111111111111111111111111111");
        var second = MakeProject("two", "22222222222222222222222222222222");
        var root = MakeDir("saves");
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = first },
            Lend = _ => new LentHostOptions { ProjectStorage = id => new NativeStorage(Path.Combine(root, id)) },
            Paused = true,
            RequestFrame = _ => { },
        });
        HostStorage Storage() => host.TryGetApp("main")!.World.GetObjectResource<HostStorage>(CoreResources.Storage)!;
        await Storage().SetAsync("test", "one");
        await host.OpenProjectAsync(second);
        Assert.Null(await Storage().GetAsync("test"));
        await Storage().SetAsync("test", "two");
        await host.OpenProjectAsync(first);
        Assert.Equal("one", await Storage().GetAsync("test"));
        await host.OpenProjectAsync(second);
        Assert.Equal("two", await Storage().GetAsync("test"));
    }

    private sealed class DiskThatTakesItsTime(int readMs = 0) : HostStorage
    {
        private readonly MemoryStorage _disk = new();
        public override string Backend => "slow";
        protected internal override async ValueTask<string?> ReadAsync(string key, CancellationToken cancellationToken)
        {
            await Task.Delay(readMs, cancellationToken);
            return await _disk.GetAsync(key, cancellationToken);
        }
        protected internal override async ValueTask PutAsync(string key, string value, CancellationToken cancellationToken)
        {
            await Task.Delay(300, cancellationToken);
            await _disk.SetAsync(key, value, cancellationToken);
        }
        protected internal override ValueTask DeleteAsync(string key, CancellationToken cancellationToken) => _disk.RemoveAsync(key, cancellationToken);
        protected internal override ValueTask<IReadOnlyList<string>> ListAsync(string prefix, CancellationToken cancellationToken) => _disk.KeysAsync(prefix, cancellationToken);
    }

    [Fact]
    public async Task WhatAGameSavesWhileItPlaysAgainIsNotSavedLaterEither()
    {
        List<string> saved = [];
        var disk = new DiskThatTakesItsTime(readMs: 300);
        var side = new PlayerSide(open: false) { Saved = saved.Add };
        var storage = side.Of(new LentHostOptions { Storage = disk }).Storage!;
        // Its turn comes only after the App has become the one of the player.
        _ = storage.GetAsync("slot");
        storage.Write("slot", "again");
        side.Open();
        storage.Write("best", "12");
        await storage.WrittenAsync();
        Assert.Equal(["best"], await disk.KeysAsync());
        Assert.Equal(["best"], saved);
    }

    [Fact]
    public async Task ARebuiltAppFindsWhatTheEarlierOneSavedLast()
    {
        List<string?> found = [];
        var disk = new DiskThatTakesItsTime();
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs
            {
                GamePlugin = new PluginDefinition("test.saver",
                    register: [SystemDefinition.Define("test.save", on: CoreSchedules.Startup, run: static (HostStorage storage) => storage.Write("best", "12"))],
                    start: async (ctx, _, ct) => found.Add(await ctx.World.Resource<HostStorage>().GetAsync("best", ct))),
            },
            Lend = _ => new LentHostOptions { Storage = disk },
            Paused = true,
            RequestFrame = _ => { },
        });
        host.TryGetApp("main")!.Step(0.1);
        await host.RebuildAsync("main");
        Assert.Equal([null, "12"], found);
    }

    [Fact]
    public async Task OpenAndCloseProject_KeepsCurrentStateOnInvalidPath()
    {
        const string gameSrc = """
            using Icicle.Core;
            public sealed class Game : IPlugin
            {
                public string Name => "sample.game";
                public void Build(IAppBuilder app, System.Text.Json.Nodes.JsonObject config) { }
            }
            """;
        var projA = CreateCsProject("proj-a", gameSrc);
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = projA },
            Editor = _ => new PluginDefinition("test.editor"),
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });

        var missingDir = Path.Combine(_tempRoot, "does-not-exist");
        await Assert.ThrowsAsync<IcicleError>(() => host.OpenProjectAsync(missingDir));
        Assert.Equal(Path.GetFullPath(projA), host.Project?.Root);
        Assert.Equal(2, host.Apps().Count);

        await host.CloseProjectAsync();
        Assert.Null(host.Project);
        Assert.Single(host.Apps());
        Assert.Equal("editor", host.Apps()[0].AppId);
    }

    [Fact]
    public async Task ImportFiles_CopiesDroppedFilesIntoTheNamedFolder()
    {
        var proj = CreateCsProject("drop-project", """
            using Icicle.Core;
            public static class Game { public static IPlugin CreatePlugin() => new PluginDefinition("drop.game"); }
            """);
        Directory.CreateDirectory(Path.Combine(proj, "assets", "props"));
        var dropped = Path.Combine(MakeDir("desktop"), "notes.txt");
        await File.WriteAllTextAsync(dropped, "hello");
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = proj },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });

        var client = new ProtocolClient(host.Connect("main"));
        var answer = (await client.CallAsync("host.import_files", new JsonObject
        {
            ["paths"] = new JsonArray(dropped),
            ["folder"] = "assets/props",
        }))!.AsObject();

        Assert.Empty(answer["failed"]!.AsArray());
        Assert.Equal("assets/props/notes.txt", Assert.Single(answer["imported"]!.AsArray())!["path"]!.GetValue<string>());
        Assert.Equal("hello", await File.ReadAllTextAsync(Path.Combine(proj, "assets", "props", "notes.txt")));
    }

    [Fact]
    public async Task RebuildApp_RunsOnTheExecutorItNamesAndOtherwiseKeepsTheEarlierOne()
    {
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = MakeCounterPlugin() },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });
        var client = new ProtocolClient(host.Connect("main"));
        async Task<string> RebuildAsync(JsonObject parameters) =>
            (await client.CallAsync("host.rebuild_app", parameters))!["executor"]!.GetValue<string>();

        var parallel = await RebuildAsync(new JsonObject { ["appId"] = "main", ["executor"] = "parallel" });
        var single = await RebuildAsync(new JsonObject { ["appId"] = "main", ["executor"] = "single" });
        Assert.NotEqual(parallel, single);
        Assert.Equal(single, await RebuildAsync(new JsonObject { ["appId"] = "main" }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NativeAppHost_OpensAnEditAppWhoseFirstStepFailsAndSaysWhy(bool paused)
    {
        var frames = new Queue<Action<double>>();
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs
            {
                Mode = AppMode.Edit,
                GamePlugin = new PluginDefinition("test.torn", register:
                    [SystemDefinition.Define("test.tear", on: CoreSchedules.PostUpdate, run: static (TimeData _) => throw new InvalidOperationException("the map is torn"))]),
            },
            Paused = paused,
            RequestFrame = frames.Enqueue,
            WatchCode = false,
        });
        while (frames.TryDequeue(out var frame)) frame(0);

        var main = Assert.Single(host.Apps());
        Assert.Equal("paused", main.Status);
        Assert.Contains("the map is torn", main.LastError);
        Assert.Contains(host.TryGetApp("main")!.Log.Read(minLevel: LogLevel.Error).Records, static record => record.Message.Contains("the map is torn"));
    }

    [Fact]
    public async Task NativeAppHost_OpenProjectRollsBackOnCompileFailureAndAbortedBuildLeavesNoPendingFrame()
    {
        var goodDir = Path.Combine(_tempRoot, "open-good");
        TestProject.Write(goodDir, """
            using Icicle.Core;
            public static class Game { public static IPlugin CreatePlugin() => new PluginDefinition("good.game"); }
            """);

        var brokenDir = Path.Combine(_tempRoot, "open-broken");
        TestProject.Write(brokenDir, "public static class Broken { syntax error");

        var scheduled = 0;
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = goodDir },
            Paused = true,
            RequestFrame = _ => Interlocked.Increment(ref scheduled),
            WatchCode = false,
        });

        // 1) Direct C# OpenProjectAsync rolls back when Game.cs fails to compile.
        await Assert.ThrowsAsync<IcicleError>(() => host.OpenProjectAsync(brokenDir));
        Assert.Equal(Path.GetFullPath(goodDir), host.Project?.Root);
        Assert.NotNull(host.TryGetApp("main"));

        // 2) host.open_project RPC shares the exact same transactional rollback.
        var client = new ProtocolClient(host.Connect("main"));
        await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("host.open_project", new JsonObject { ["path"] = brokenDir }));
        Assert.Equal(Path.GetFullPath(goodDir), host.Project?.Root);
        Assert.NotNull(host.TryGetApp("main"));

        // 3) Aborted unpaused BuildAndStartAppAsync (checkBeforeCommit throws) must not schedule a frame for the disposed App.
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var startCalls = 0;
        var slowPlugin = new PluginDefinition(
            "slow.abort",
            start: async (_, _, _) =>
            {
                if (Interlocked.Increment(ref startCalls) == 2)
                {
                    entered.TrySetResult();
                    await release.Task.ConfigureAwait(false);
                }
            });

        var slowScheduled = 0;
        await using var raceHost = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = slowPlugin },
            Paused = true,
            RequestFrame = _ => Interlocked.Increment(ref slowScheduled),
            WatchCode = false,
        });
        var createTask = raceHost.CreateAsync(new CreateAppRequest { AppId = "race", Mode = AppMode.Play, Paused = false });
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        var closeTask = raceHost.CloseProjectAsync();
        release.TrySetResult();
        await Assert.ThrowsAnyAsync<Exception>(() => createTask);
        await closeTask;
        Assert.Equal(0, Volatile.Read(ref slowScheduled));
        raceHost.Tick(100.0);
    }

    [Fact]
    public async Task NativeAppHost_ConnectIsVersionedHonorsReadOnlyResizesWindowTexturesAndKeepsWindowsOverARebuild()
    {
        // 1) ReadOnly host enforces read-only through direct IVersionedRpcTransport.CallNodeAsync.
        await using (var roHost = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            ReadOnly = true,
            Paused = true,
            RequestFrame = static _ => { },
            WatchCode = false,
            Launch = new AppLaunchInputs { GamePlugin = new PluginDefinition("test.ro") },
        }))
        {
            var send = roHost.Connect("main");
            var transport = Assert.IsAssignableFrom<IVersionedRpcTransport>(send.Target);
            var err = await Assert.ThrowsAsync<IcicleError>(() => transport.CallNodeAsync(
                "world.apply",
                new JsonObject { ["ops"] = new JsonArray() }));
            Assert.Equal(IcicleErrorCodes.Forbidden, err.Code);
        }

        // 2) WindowTextureTarget honors IPresentationTarget.RequestResize from both render.set_window_size and render.add_window via raw RPC.
        var rwHost = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Paused = true,
            RequestFrame = static _ => { },
            WatchCode = false,
            Launch = new AppLaunchInputs
            {
                GamePlugin = new PluginDefinition("test.win"),
                Engine = new([Icicle.Render.RenderPlugins.Default], []),
            },
        });
        await using (rwHost)
        {
            var rwSend = rwHost.Connect("main");
            var rwTransport = Assert.IsAssignableFrom<IVersionedRpcTransport>(rwSend.Target);
            var v0 = rwTransport.ChangeVersion;
            var rawClient = new ProtocolClient(rwSend);
            await rawClient.CallAsync("render.set_window_size", new JsonObject { ["width"] = 640, ["height"] = 360 });
            var mainTarget = rwHost.WindowTextures.PresentationTargets("main").GetOrCreate("main");
            Assert.Equal(640u, mainTarget.Width);
            Assert.Equal(360u, mainTarget.Height);
            Assert.Equal(1f, mainTarget.ScaleFactor);
            await rawClient.CallAsync("render.set_window_size", new JsonObject { ["width"] = 640, ["height"] = 360, ["scaleFactor"] = 1.5 });
            await rawClient.CallAsync("render.set_window_size", new JsonObject { ["width"] = 640, ["height"] = 360 });
            Assert.Equal(1.5f, mainTarget.ScaleFactor);

            await rawClient.CallAsync("render.add_window", new JsonObject { ["window"] = "aux", ["width"] = 320, ["height"] = 240 });
            var auxTarget = rwHost.WindowTextures.PresentationTargets("main").GetOrCreate("aux");
            Assert.Equal(320u, auxTarget.Width);
            Assert.Equal(240u, auxTarget.Height);

            async Task HasBothWindowsAsync() => Assert.Equal(["main 640x360", "aux 320x240"],
                (await rawClient.CallAsync("render.view_info"))!["windows"]!.AsArray().Select(static w => $"{w!["id"]} {w["width"]}x{w["height"]}"));
            await rwHost.RebuildAsync("main");
            Assert.True(rwTransport.ChangeVersion > v0);
            await HasBothWindowsAsync();
            await rwHost.StartAgainAsync("main", new StartData(1));
            await HasBothWindowsAsync();
            Assert.False(new ProtocolClient(rwHost.TryGetApp("main")!.Inspection.CreateHandler()).IsDirectInProcess);
        }
    }

    [Fact]
    public async Task ARebuildWaitsForTheStepUnderWay()
    {
        using var release = new ManualResetEventSlim();
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var hold = SystemDefinition.Define("test.hold", _ =>
        {
            if (entered.TrySetResult()) release.Wait();
        });
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            WatchCode = false,
            Launch = new AppLaunchInputs
            {
                GameFactory = _ => new PluginDefinition("test.held", build: (app, _) => app.AddSystems(CoreSchedules.Update, [hold])),
            },
        });
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
            var rebuild = host.RebuildAsync("main");
            Assert.NotSame(rebuild, await Task.WhenAny(rebuild, Task.Delay(500)));
            release.Set();
            Assert.Equal(2, (await rebuild).Generation);
        }
        finally
        {
            release.Set();
        }
    }

    [Fact]
    public async Task HttpTransport_ServesAppsAndRpc_WritesEndpointFile_AndPinDetectsRebuildAndDispose()
    {
        const string gameSrc = """
            using Icicle.Core;
            public sealed class Game : IPlugin
            {
                public string Name => "http.game";
                public void Build(IAppBuilder app, System.Text.Json.Nodes.JsonObject config) { }
            }
            """;
        var projDir = CreateCsProject("http-proj", gameSrc);
        HttpServing? server = null;
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePath = projDir },
            Editor = _ => new PluginDefinition("test.editor"),
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
            OnAppsChanged = () => server?.AppsChanged(),
        });

        // The host runs no frames, so requests may start on the calling thread.
        server = await InspectionTransport.ServeHttpAsync(host, new HttpServeOptions(Port: 0), static send => send);
        await using var _ = server;

        var endpointPath = Path.Combine(projDir, EndpointFile.EndpointFileName);
        Assert.True(File.Exists(endpointPath));

        // GET /__icicle/apps lists main (game) and editor (editor).
        using var http = new HttpClient(new SocketsHttpHandler { UseProxy = false });
        var appsUrl = server.Url.Replace("/__icicle/rpc", "/__icicle/apps", StringComparison.Ordinal);
        var appsJson = JsonNode.Parse(await http.GetStringAsync(appsUrl))!.AsArray();
        Assert.Equal(2, appsJson.Count);

        // Unknown appId returns 404 JSON-RPC -32001 / icicle.unknown_name.
        using var badResp = await http.PostAsync(
            $"{server.Url}/nope",
            new StringContent("{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"app.info\"}", Encoding.UTF8, "application/json"));
        Assert.Equal(HttpStatusCode.NotFound, badResp.StatusCode);
        var badBody = JsonNode.Parse(await badResp.Content.ReadAsStringAsync())!.AsObject();
        Assert.Equal(-32001, badBody["error"]!["code"]!.GetValue<int>());
        Assert.Equal(IcicleErrorCodes.UnknownName, badBody["error"]!["data"]!["kind"]!.GetValue<string>());

        // Unpinned auto client calls main and auto/editor reaches editor.
        var autoClient = new ProtocolClient(HttpRpcClient.ConnectHttp("auto", new HttpRpcClientOptions(Project: projDir)));
        var mainInfo = (await autoClient.AppInfoAsync())!.AsObject();
        Assert.Equal("play", mainInfo["mode"]!.GetValue<string>());

        var editorClient = new ProtocolClient(HttpRpcClient.ConnectHttp("auto/editor", new HttpRpcClientOptions(Project: projDir)));
        var edInfo = (await editorClient.AppInfoAsync())!.AsObject();
        Assert.Equal(host.Apps().Single(a => a.AppId == "editor").Instance, edInfo["instance"]!.GetValue<string>());

        // Pinned client chooses latest non-editor Game App (main, NOT editor!) and fails with icicle.disconnected after rebuild.
        var pinnedClient = new ProtocolClient(HttpRpcClient.ConnectHttp("auto", new HttpRpcClientOptions(Project: projDir, Pin: true)));
        var pinnedFirst = (await pinnedClient.AppInfoAsync())!.AsObject();
        Assert.Equal(mainInfo["instance"]!.GetValue<string>(), pinnedFirst["instance"]!.GetValue<string>());

        await host.RebuildAsync("main");
        var rebuildErr = await Assert.ThrowsAsync<IcicleError>(() => pinnedClient.AppInfoAsync());
        Assert.Equal(IcicleErrorCodes.Disconnected, rebuildErr.Code);

        // Reconnect pinned to rebuilt main, then dispose main -> icicle.disconnected.
        var pinned2 = new ProtocolClient(HttpRpcClient.ConnectHttp("auto", new HttpRpcClientOptions(Project: projDir, Pin: true)));
        await pinned2.AppInfoAsync();
        await host.DisposeAppAsync("main");
        var goneErr = await Assert.ThrowsAsync<IcicleError>(() => pinned2.AppInfoAsync());
        Assert.Equal(IcicleErrorCodes.Disconnected, goneErr.Code);

        await server.CloseAsync();
        Assert.False(File.Exists(endpointPath));
    }

    [Fact]
    public async Task StdioTransport_PreservesOrderAndPushesNotifications()
    {
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = MakeCounterPlugin() },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });

        var inputLines = string.Join('\n',
        [
            "{\"jsonrpc\":\"2.0\",\"id\":1,\"method\":\"app.info\",\"params\":{}}",
            "{\"jsonrpc\":\"2.0\",\"id\":2,\"method\":\"host.create_app\",\"params\":{\"appId\":\"aux\",\"mode\":\"play\",\"paused\":true}}",
            "{\"jsonrpc\":\"2.0\",\"id\":3,\"method\":\"host.apps\",\"params\":{}}",
        ]);
        using var reader = new StringReader(inputLines);
        using var writer = new StringWriter();

        // The host runs no frames, so requests may start on the calling thread.
        await InspectionTransport.ServeStdioLinesAsync(host, reader, writer, static send => send);

        var lines = writer.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        var responses = new List<JsonObject>();
        var sawNotification = false;
        foreach (var line in lines)
        {
            var obj = JsonNode.Parse(line)!.AsObject();
            if (obj.TryGetPropertyValue("method", out var m) && m?.GetValue<string>() == "host.apps_changed")
                sawNotification = true;
            else if (obj.ContainsKey("id"))
                responses.Add(obj);
        }

        Assert.True(sawNotification);
        Assert.Equal([1, 2, 3], responses.Select(r => r["id"]!.GetValue<int>()).ToArray());
        Assert.Equal(2, responses[2]["result"]!.AsArray().Count);
    }

    [Fact]
    public async Task ServeInProcess_StartsPaused_AndRejectsAfterClose()
    {
        await using var served = await InspectionTransport.ServeInProcessAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = MakeCounterPlugin() },
            RequestFrame = _ => { },
            WatchCode = false,
        });
        var client = new ProtocolClient(served.Send);
        var info = (await client.AppInfoAsync())!.AsObject();
        Assert.True(info["paused"]!.GetValue<bool>());

        await served.CloseAsync();
        var err = await Assert.ThrowsAsync<IcicleError>(() => client.AppInfoAsync());
        Assert.Equal(IcicleErrorCodes.Disconnected, err.Code);
    }

    [Fact]
    public async Task HeadlessRunner_MapsExitCodes01234_GoldenCompare_Save_AndDiffRuns()
    {
        var work = MakeDir("headless");
        var goldenDir = MakeDir("headless-golden");
        var shotBytes = new byte[2 * 2 * 4];
        shotBytes[0] = 255; shotBytes[3] = 255;

        var shotMethod = InspectionMethodDefinition.DefineAsync(
            "render.screenshot",
            "Writes a deterministic 2x2 RGBA PNG.",
            InspectionEffect.Read,
            JsonSchemaValidator.ObjectSchema(new Dictionary<string, JsonObject>
            {
                ["name"] = JsonSchemaValidator.StringSchema(),
                ["path"] = JsonSchemaValidator.StringSchema(),
            }, ["name", "path"]),
            JsonSchemaValidator.OpenObjectSchema(),
            async (p, ctx) =>
            {
                var path = p.String("path");
                var name = p.String("name");
                await ctx.App.Host.Files!.WriteAsync(path, PngCodec.Encode(new RgbaImage(2, 2, shotBytes)));
                return new JsonObject { ["name"] = name, ["path"] = path };
            });

        var renderShotPlugin = new PluginDefinition("icicle.render_shot", register: [shotMethod]);
        var plugin = new PluginDefinition(
            "test.shot",
            requires: [renderShotPlugin],
            register: [DefineCounterComponent()]);

        // Seed golden image first.
        await File.WriteAllBytesAsync(Path.Combine(goldenDir, "s1.png"), PngCodec.Encode(new RgbaImage(2, 2, shotBytes)));

        var saveFile = Path.Combine(work, "final.scene");
        var okRun = await HeadlessRunner.RunHeadlessAsync(new RunOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = plugin, Root = work },
            Frames = 2,
            Shots = [new ShotRequest(1, "s1")],
            GoldenDir = goldenDir,
            HashEvery = 1,
            SavePath = saveFile,
        });
        Assert.True(okRun.Ok, string.Join("; ", okRun.Errors.Select(e => $"{e.Kind}: {e.Message}")));
        Assert.Equal(0, okRun.ExitCode);
        Assert.Equal(2, okRun.Frames);
        Assert.Single(okRun.Shots);
        Assert.Equal(GoldenStatus.Match, okRun.Shots[0].Golden?.Status);
        Assert.True(File.Exists(saveFile));

        // Exit code 1: expectHash mismatch.
        var failExpect = await HeadlessRunner.RunHeadlessAsync(new RunOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = plugin, Root = work },
            Frames = 1,
            ExpectHash = "0000000000000000",
        });
        Assert.False(failExpect.Ok);
        Assert.Equal(1, failExpect.ExitCode);

        // Exit code 2: invalid input / bad script.
        var badScript = Path.Combine(work, "bad.run");
        await File.WriteAllTextAsync(badScript, "format = \"wrong@99\"\nsteps = []\n");
        var badInput = await HeadlessRunner.RunHeadlessAsync(new RunOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = plugin, Root = work },
            ScriptPath = badScript,
        });
        Assert.Equal(2, badInput.ExitCode);

        // Exit code 2: a shot with no launch Root to write it under.
        var shotWithoutRoot = await HeadlessRunner.RunHeadlessAsync(new RunOptions
        {
            Launch = new AppLaunchInputs { GamePlugin = plugin },
            Shots = [new ShotRequest(1, "s1")],
        });
        Assert.Equal(2, shotWithoutRoot.ExitCode);
        Assert.Contains(shotWithoutRoot.Errors, e => e.Kind == IcicleErrorCodes.InvalidInput && e.Message.Contains("--shot", StringComparison.Ordinal));

        // Exit code 3: runtime error in System.
        var crashPlugin = new PluginDefinition(
            "test.crash",
            build: (app, _) => app.AddSystems(CoreSchedules.Update, [
                SystemDefinition.Define("test.boom", _ => throw new InvalidOperationException("kaboom")),
            ]));
        var runtimeErr = await HeadlessRunner.RunHeadlessAsync(new RunOptions { Launch = new AppLaunchInputs { GamePlugin = crashPlugin }, Frames = 1 });
        Assert.Equal(3, runtimeErr.ExitCode);

        // Exit code 4: icicle.gpu error.
        var gpuErrPlugin = new PluginDefinition(
            "test.gpuerr",
            startSync: (_, _) => throw new IcicleError(IcicleErrorCodes.Gpu, "no vulkan"));
        var gpuErr = await HeadlessRunner.RunHeadlessAsync(new RunOptions { Launch = new AppLaunchInputs { GamePlugin = gpuErrPlugin }, Frames = 1 });
        Assert.Equal(4, gpuErr.ExitCode);

        // DiffRuns detects exact diverging frame when seed/script differs.
        var scriptA = new RunScript(RunScript.CurrentFormat, [
            new RunScriptStep(1, "world.apply", new JsonObject
            {
                ["ops"] = new JsonArray(new JsonObject
                {
                    ["op"] = "spawn",
                    ["sceneId"] = "e1",
                    ["components"] = new JsonObject { ["test.Counter"] = new JsonObject { ["value"] = 1 } },
                }),
            }),
        ]);
        var scriptB = new RunScript(RunScript.CurrentFormat, [
            new RunScriptStep(1, "world.apply", new JsonObject
            {
                ["ops"] = new JsonArray(new JsonObject
                {
                    ["op"] = "spawn",
                    ["sceneId"] = "e1",
                    ["components"] = new JsonObject { ["test.Counter"] = new JsonObject { ["value"] = 99 } },
                }),
            }),
        ]);
        var runA = await HeadlessRunner.RunHeadlessAsync(new RunOptions { Launch = new AppLaunchInputs { GamePlugin = plugin }, Frames = 2, HashEvery = 1, Script = scriptA });
        var runB = await HeadlessRunner.RunHeadlessAsync(new RunOptions { Launch = new AppLaunchInputs { GamePlugin = plugin }, Frames = 2, HashEvery = 1, Script = scriptB });
        var diff = await HeadlessRunner.DiffRunsAsync(runA, runB);
        Assert.Equal(1, diff.Frame);
        Assert.NotNull(diff.Differences);
        Assert.NotEmpty(diff.Differences);
    }

    [Fact]
    public async Task ProjectIds_AndProjectBaker_AssignCheckAndBakeOffline()
    {
        var game = new PluginDefinition("bake.game");
        var proj = CreateCsProject(
            "bake-proj",
            "public sealed class Game {}\n",
            "format = \"icicle.scene@1\"\nentities = []\n");
        var rawData = "hello-baked-asset"u8.ToArray();
        await File.WriteAllBytesAsync(Path.Combine(proj, "assets", "data.bin"), rawData);

        var beforeCheck = await ProjectIds.CheckProjectIdsAsync(proj, game);
        Assert.NotEmpty(beforeCheck);

        var assigned = await ProjectIds.AssignProjectIdsAsync(proj, fix: true, gamePlugin: game);
        Assert.Empty(assigned.Problems);
        Assert.NotEmpty(assigned.Changes);

        var listed = await ProjectIds.ListAssetIdsAsync(proj, game);
        Assert.Contains(listed, x => x.Path == "assets/main.scene");

        var afterCheck = await ProjectIds.CheckProjectIdsAsync(proj, game);
        Assert.Empty(afterCheck);

        var outDir = MakeDir("bake-out");
        var bakedDir = Path.Combine(outDir, "content");
        const long bakeTs = 1_796_507_438_123L;
        var bake = await ProjectBaker.BakeAsync(proj, outDir, gamePlugin: game, buildTimestamp: bakeTs);
        Assert.Empty(bake.Problems);
        Assert.Equal(2, bake.Assets);
        Assert.Equal(bakeTs, bake.BuildTimestamp);
        var packPath = Path.Combine(bakedDir, $"base-{bakeTs}.icpak");
        Assert.Equal(packPath, bake.PackPath);
        Assert.True(File.Exists(packPath));
        Assert.False(File.Exists(Path.Combine(bakedDir, "manifest.json")));
        Assert.Empty(Directory.GetFiles(bakedDir, "*.bin"));

        using (var openedPack = OpenedContentPack.Open(packPath))
        {
            Assert.Equal(bakeTs, openedPack.Toc.BuildTimestamp);
            var expectedHash = Convert.ToHexStringLower(SHA256.HashData(rawData));
            Assert.Equal(expectedHash, openedPack.Toc.Assets["assets/data.bin"]);
            Assert.Equal(rawData, await openedPack.Layer.ReadEntryAsync(expectedHash));
            Assert.True(openedPack.Toc.Ids.ContainsKey("assets/main.scene"));
        }

        // Re-baking removes superseded base-*.icpak so deleted assets are not revived.
        File.Delete(Path.Combine(proj, "assets", "data.bin"));
        var rebake = await ProjectBaker.BakeAsync(proj, outDir, gamePlugin: game, buildTimestamp: bakeTs + 1);
        Assert.Empty(rebake.Problems);
        Assert.Equal(1, rebake.Assets);
        Assert.False(File.Exists(packPath));
        Assert.Single(Directory.GetFiles(bakedDir, "base-*.icpak"));
        using (var afterRebake = ContentPackSet.OpenDirectory(bakedDir))
            Assert.False(afterRebake.MergedManifest.Assets.ContainsKey("assets/data.bin"));

        // Broken reference blocks bake and leaves pack unwritten.
        var brokenProj = CreateCsProject(
            "broken-proj",
            "public sealed class Game {}\n",
            "format = \"icicle.scene@1\"\n[[entities]]\nid = \"a\"\n[entities.components.\"test.Ref\"]\nscene = \"icicle.scene:assets/missing.scene\"\n");
        var brokenOut = MakeDir("broken-out");
        var brokenRes = await ProjectBaker.BakeAsync(brokenProj, brokenOut, gamePlugin: game);
        Assert.NotEmpty(brokenRes.Problems);
        Assert.Null(brokenRes.PackPath);
        Assert.False(ContentPackStore.HasPacks(Path.Combine(brokenOut, "content")));
    }

    [Fact]
    public async Task FileImporter_AndSystemFiles_HandleEdgeCases()
    {
        var proj = CreateCsProject("import-proj", "public sealed class Game {}\n");
        var ext = Path.Combine(MakeDir("external"), "tex.png");
        await File.WriteAllBytesAsync(ext, [1, 2, 3]);

        var r1 = await FileImporter.ImportAsync(proj, ["assets", "src"], [ext, ext, "relative.png"], "assets");
        Assert.Equal(["assets/tex.png", "assets/tex-2.png"], r1.Imported.Select(i => i.Path).ToArray());
        Assert.Single(r1.Failed);

        // SystemFiles invokes expected commands cleanly.
        var calls = new List<(string Cmd, IReadOnlyList<string> Args, bool Stay)>();
        var sys = SystemFiles.Create(
            OSPlatform.Linux,
            (cmd, args, stay, _) =>
            {
                calls.Add((cmd, args, stay));
                if (cmd == "zenity") return Task.FromResult(new ProcessLaunchResult(0, "/tmp/a.png\n/tmp/b.png\n"));
                return Task.FromResult(new ProcessLaunchResult(0, string.Empty));
            },
            codeEditor: "nvim");

        await sys.OpenCodeAsync("/proj/src/Game.cs", "/proj");
        var picked = await sys.PickFilesAsync(folder: false, multiple: true);
        Assert.Equal("nvim", calls[0].Cmd);
        Assert.True(calls[0].Stay);
        Assert.Equal(["/tmp/a.png", "/tmp/b.png"], picked);
    }

    [Fact]
    public async Task FileImporter_UnreadableSource_ReportsOneFailureAndLeavesNoFile()
    {
        if (!OperatingSystem.IsLinux()) return;
        var proj = CreateCsProject("import-unreadable", "public sealed class Game {}\n");

        // /proc/self/mem exists and opens for reading, but reading offset 0 fails with EIO.
        var result = await FileImporter.ImportAsync(proj, ["assets"], ["/proc/self/mem"], "assets")
            .WaitAsync(TimeSpan.FromSeconds(5));

        Assert.Empty(result.Imported);
        Assert.Equal("/proc/self/mem", Assert.Single(result.Failed).Source);
        Assert.Empty(Directory.GetFiles(Path.Combine(proj, "assets")));
    }

    [Fact]
    public async Task Connect_ForwardsRpcSubscribeNotifications()
    {
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs
            {
                GamePlugin = new PluginDefinition("test.log"),
            },
            Paused = true,
            RequestFrame = _ => { },
            WatchCode = false,
        });

        var pushed = new List<string>();
        var send = host.Connect("main", new AppConnectOptions(Notify: pushed.Add));
        var client = new ProtocolClient(send);
        var sub = (await client.CallAsync("rpc.subscribe", new JsonObject { ["method"] = "log.read" }))!.AsObject();
        Assert.NotNull(sub["subscription"]);

        host.TryGetApp("main")!.Log.Write(LogLevel.Info, "test", "hello");
        await client.CallAsync("app.step", new JsonObject { ["frames"] = 1 });
        Assert.Contains(pushed, msg => msg.Contains("rpc.notify", StringComparison.Ordinal) && msg.Contains("hello", StringComparison.Ordinal));
    }

    internal sealed class FakeGpu(Func<IGpuDevice> makeDevice) : IGpu
    {
        public Task<IGpuAdapter?> RequestAdapterAsync(GpuRequestAdapterOptions? options = null) =>
            Task.FromResult<IGpuAdapter?>(new FakeGpuAdapter(makeDevice));
        public GpuTextureFormat GetPreferredCanvasFormat() => GpuTextureFormat.Bgra8Unorm;
        public void Dispose() { }
    }

    private sealed class FakeGpuAdapter(Func<IGpuDevice> makeDevice) : IGpuAdapter
    {
        public IReadOnlySet<string> Features { get; } = new HashSet<string>(["indirect-first-instance"]);
        public GpuLimits Limits { get; } = new();
        public GpuAdapterInfo Info { get; } = new();
        public Task<IGpuDevice> RequestDeviceAsync(GpuDeviceDescriptor? descriptor = null) =>
            Task.FromResult(makeDevice());
        public void Dispose() { }
    }

    internal sealed class FakeGpuDevice(Task<GpuDeviceLostInfo> lost, Action? onDestroy = null) : IGpuDevice
    {
        public string Label { get; set; } = string.Empty;
        public IReadOnlySet<string> Features { get; } = new HashSet<string>(["indirect-first-instance"]);
        public GpuLimits Limits { get; } = new();
        public GpuAdapterInfo AdapterInfo { get; } = new();
        public IGpuQueue Queue => throw new NotSupportedException();
        public Task<GpuDeviceLostInfo> Lost { get; } = lost;
        public event Action<GpuError>? UncapturedError { add { } remove { } }
        public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) => throw new NotSupportedException();
        public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => new FakeGpuTexture(descriptor);
        public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => throw new NotSupportedException();
        public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => throw new NotSupportedException();
        public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor) => throw new NotSupportedException();
        public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) => throw new NotSupportedException();
        public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => throw new NotSupportedException();
        public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => throw new NotSupportedException();
        public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) => throw new NotSupportedException();
        public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => throw new NotSupportedException();
        public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) => throw new NotSupportedException();
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => throw new NotSupportedException();
        public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => throw new NotSupportedException();
        public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => throw new NotSupportedException();
        public void PushErrorScope(GpuErrorFilter filter) { }
        public Task<GpuError?> PopErrorScopeAsync() => Task.FromResult<GpuError?>(null);
        public void Destroy() => onDestroy?.Invoke();
        public void Dispose() => Destroy();
    }

    private sealed class FakeGpuTexture(GpuTextureDescriptor desc) : IGpuTexture
    {
        public string Label { get; set; } = desc.Label;
        public uint Width { get; } = desc.Size.Width;
        public uint Height { get; } = desc.Size.Height;
        public uint DepthOrArrayLayers { get; } = desc.Size.DepthOrArrayLayers;
        public uint MipLevelCount { get; } = desc.MipLevelCount;
        public uint SampleCount { get; } = desc.SampleCount;
        public GpuTextureDimension Dimension { get; } = desc.Dimension;
        public GpuTextureFormat Format { get; } = desc.Format;
        public GpuTextureUsage Usage { get; } = desc.Usage;
        public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null) => throw new NotSupportedException();
        public void Destroy() { }
        public void Dispose() { }
    }
}
