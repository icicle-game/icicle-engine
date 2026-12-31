using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Particles;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.VisibilityBuffer;
using Icicle.Tests;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class SessionTeardownGpuTests
{
    private const string Vfx = """
        format = "icicle.vfx@1"
        [[emitters]]
        name = "smoke"
        capacity = 64
        duration = 2.0
        looping = true
        [emitters.spawn]
        rate = 60.0
        [emitters.init]
        lifetime = [1.0, 1.5]
        size = [0.5, 0.7]
        [emitters.render]
        mode = "billboard"
        blend = "alpha"
        """;

    // A camera at z = 3 on the Render Path the plugin draws with, looking at what the plugin draws.
    private static void Populate(App app, string plugin)
    {
        var path = plugin switch
        {
            "icicle.visibilityBuffer" => VisibilityBufferRenderer.PathId,
            "icicle.2d" => "icicle.2d",
            _ => ForwardPlusRenderer.PathId,
        };
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
            path == "icicle.2d"
                ? CameraComponents.Projection.Init(("kind", "orthographic"), ("scaling", "fixedHeight"), ("height", 4f), ("near", 0.1f), ("far", 20f))
                : CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
            CameraComponents.Camera.Init(("path", path), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
        switch (plugin)
        {
            case "icicle.2d":
                app.World.Spawn(CoreComponents.Transform.Init(), SpriteComponents.Sprite.Init(("size", new[] { 2f, 2f }), ("color", new[] { 1f, 0f, 0f, 1f })));
                return;
            case "icicle.particles":
                app.World.Spawn(CoreComponents.Transform.Init(), ParticlePlugin.ParticleSystem.Init(("effect", app.Assets.Create("icicle.vfx:teardown/smoke.vfx", VfxAsset.ParseToml(Vfx))), ("seed", 7u)));
                return;
            case "icicle.gi":
                app.World.InsertResource(GiResources.GlobalIllumination, ("enabled", 1u), ("preset", "low"));
                break;
        }
        var mesh = app.Assets.Create("icicle.mesh:teardown/cube.mesh", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
        var material = app.Assets.Create("icicle.material:teardown/red.mat", MaterialData.Create(
            BuiltInShadingModels.Pbr,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(0.9, 0.2, 0.1, 1.0) }));
        var cube = app.World.Spawn(CoreComponents.Transform.Init(), MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material)));
        if (plugin == "icicle.lightmap")
            app.World.Insert(cube, LightmapPlugin.LightmapStatic.Init());
        if (plugin == "icicle.lighting")
            app.World.Spawn(CoreComponents.Transform.Init(), LightingComponents.ReflectionProbe.Init(("halfExtents", new[] { 4f, 4f, 4f })));
    }

    // Puts the plugin's baked data on the GPU: lightmap atlases and reflection probe maps live in Texture Pages.
    private static async Task BakeAsync(App app, string plugin)
    {
        if (plugin == "icicle.lightmap")
            await CallRpcAsync(app, "lightmap.bake", new JsonObject { ["atlasSize"] = 16, ["samples"] = 1, ["bounces"] = 0, ["texelsPerUnit"] = 4 });
        if (plugin == "icicle.lighting")
            await CallRpcAsync(app, "render.bake_reflection_probes", new JsonObject { ["faceSize"] = 16 });
    }

    private static async Task RebuildAsync(App app)
    {
        var lost = Renderer.Of(app).Session.Generation;
        for (var attempt = 0; attempt < 200; attempt++)
        {
            app.Step(1.0 / 60.0);
            var r = Renderer.Of(app);
            if (r.Session.Generation > lost && !r.Rebuilding) break;
            await Task.Delay(10);
        }
        var rebuilt = Renderer.Of(app);
        Assert.True(rebuilt.Session.Generation > lost && !rebuilt.Rebuilding, "The render side did not rebuild after the device loss.");
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);
    }

    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.visibilityBuffer")]
    [InlineData("icicle.2d")]
    [InlineData("icicle.gi")]
    [InlineData("icicle.particles")]
    [InlineData("icicle.lightmap")]
    [InlineData("icicle.lighting")]
    public async Task ALostSessionReleasesEveryObjectItMadeBeforeTheNextSessionOpens(string plugin)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin], Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            Populate(app, plugin);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            await BakeAsync(app, plugin);
            app.Step(1.0 / 60.0);
            var device = host.CurrentDevice!;
            var lost = Renderer.Of(app);
            Assert.True(device.ActiveLayouts > 0 && device.ActiveSamplers > 0 && device.ActiveViews > 0, "The scene drew nothing.");

            device.TriggerLost();
            app.Step(1.0 / 60.0);

            Assert.Same(lost, Renderer.Of(app));
            await lost.Session.Pipelines.ReadyAsync();
            Assert.Equal(LoseableDevice.NothingLive, device.Live);

            await RebuildAsync(app);
            Assert.NotSame(device, host.CurrentDevice);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ADeviceThatLivesOnHoldsNothingOfAnAppThatIsOver()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu) { IsShared = true };
        WeakReference[] over = [await RunAsync(), await RunAsync()];
        Assert.Equal(LoseableDevice.NothingLive, host.CurrentDevice!.Live);
        for (var i = 0; i < 20 && over.Any(static app => app.IsAlive); i++)
        {
            await Task.Delay(20);
            GC.Collect();
            GC.WaitForPendingFinalizers();
        }
        Assert.DoesNotContain(over, static app => app.IsAlive);

        async Task<WeakReference> RunAsync()
        {
            await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default], Host: host));
            await app.StartAsync();
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            Populate(app, "icicle.forwardPlus");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            return new WeakReference(app);
        }
    }

    private sealed class CountingFeature(string id) : IFrameFeature, IDisposable
    {
        public int Disposed;
        public string Id => id;
        public IReadOnlyList<string>? Before => null;
        public IReadOnlyList<string>? After => null;
        public void Setup(IGraphBuilder graph) { }
        public void Dispose() => Disposed++;
    }

    [Fact]
    public async Task AFeatureItsFactoryBuiltGoesWithItsSessionWhileARegisteredInstanceStays()
    {
        var built = new List<CountingFeature>();
        var instance = new CountingFeature("test.instance");
        var features = new PluginDefinition(
            "test.features",
            requires: [RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin],
            register:
            [
                RenderFeatureEntry.Define("test.factory", _ =>
                {
                    var feature = new CountingFeature("test.factory");
                    built.Add(feature);
                    return feature;
                }),
                RenderFeatureEntry.Define(instance),
            ]);
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, features], Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            Populate(app, "icicle.forwardPlus");
            app.Step(1.0 / 60.0);
            var first = Assert.Single(built);

            host.CurrentDevice!.TriggerLost();
            app.Step(1.0 / 60.0);
            Assert.Equal(1, first.Disposed);

            await RebuildAsync(app);
            Assert.Equal(2, built.Count);
            Assert.Equal((1, 0, 0), (first.Disposed, built[1].Disposed, instance.Disposed));
        }
        finally
        {
            await app.DisposeAsync();
        }
        Assert.Equal((1, 1, 0), (built[0].Disposed, built[1].Disposed, instance.Disposed));
    }

    private static readonly ResourceDefinition BuiltResource =
        ResourceDefinition.DefineObject<CountingDisposable>("test.teardown.built", state: false);

    private sealed class CountingDisposable : IDisposable
    {
        public int Disposed;
        public void Dispose() => Disposed++;
    }

    // Steps until the render side reports that rebuilding failed, and returns that error.
    private static async Task<IcicleError> RebuildFailureAsync(App app)
    {
        for (var attempt = 0; attempt < 200; attempt++)
        {
            app.Step(1.0 / 60.0);
            if (Record.Exception(() => Renderer.LiveOf(app)) is IcicleError { Code: IcicleErrorCodes.BadState } failed)
            {
                app.Step(1.0 / 60.0);
                return failed;
            }
            await Task.Delay(10);
        }
        throw new InvalidOperationException("The rebuild did not fail.");
    }

    [Fact]
    public async Task ARebuildWhoseSessionSetupFailsTearsDownWhatItBuilt()
    {
        var built = new List<CountingDisposable>();
        var setups = new PluginDefinition(
            "test.failingSetup",
            requires: [RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin],
            register: [BuiltResource],
            start: async (ctx, _, _) =>
            {
                var renderer = ctx.World.GetObjectResource<Renderer>(Renderer.Resource)!;
                await renderer.OnSession(r =>
                {
                    built.Add(r.Own(BuiltResource, new CountingDisposable()));
                    r.Session.OnDispose(r.Session.Device.CreateSampler(new GpuSamplerDescriptor { Label = "test.teardown" }).Dispose);
                });
                await renderer.OnSession(r =>
                {
                    if (r.Session.Generation > 1)
                        throw new InvalidOperationException("The second setup refuses the new device.");
                });
            });
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, setups], Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            Populate(app, "icicle.forwardPlus");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            var first = host.CurrentDevice!;

            first.TriggerLost();
            var failed = await RebuildFailureAsync(app);

            var second = host.CurrentDevice!;
            Assert.NotSame(first, second);
            Assert.Contains("The second setup refuses the new device.", failed.Message, StringComparison.Ordinal);
            Assert.Equal([1, 1], built.Select(b => b.Disposed));
            Assert.Null(app.World.GetObjectResource<CountingDisposable>(BuiltResource));
            await Renderer.Of(app).Session.Pipelines.ReadyAsync();
            Assert.Equal(LoseableDevice.NothingLive, second.Live);
            var error = Assert.Single(app.Log.Read().Records, r => r.Level == LogLevel.Error);
            Assert.Contains("The second setup refuses the new device.", error.Message, StringComparison.Ordinal);

            // The failed session's device going down later starts no rebuild.
            second.TriggerLost();
            Assert.False(SpinWait.SpinUntil(() => Renderer.Of(app).Rebuilding, TimeSpan.FromMilliseconds(500)));
            app.Step(1.0 / 60.0);
            Assert.Same(second, host.CurrentDevice);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    // Takes the first device and refuses every later one.
    private sealed class OneDeviceTarget : IPresentationTarget
    {
        private int _configures;
        public uint Width => 32;
        public uint Height => 32;
        public float ScaleFactor => 1f;
        public GpuTextureFormat Format => GpuTextureFormat.Rgba8Unorm;
        public void Configure(IGpuDevice device, GpuTextureUsage usage = GpuTextureUsage.RenderAttachment)
        {
            if (++_configures > 1) throw new InvalidOperationException("The surface refuses the new device.");
        }
        public void Unconfigure() { }
        public IGpuTexture GetCurrentTexture() => throw new NotSupportedException("This target is never drawn to.");
        public void Present() { }
    }

    [Fact]
    public async Task ARebuildWhosePresentationTargetRefusesTheNewDeviceLeavesNoLiveSession()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu) { PresentationTargets = new Dictionary<string, IPresentationTarget> { ["main"] = new OneDeviceTarget() } };
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin], Host: host));
        await app.StartAsync();
        try
        {
            var first = host.CurrentDevice!;

            first.TriggerLost();
            var failed = await RebuildFailureAsync(app);

            var second = host.CurrentDevice!;
            Assert.NotSame(first, second);
            Assert.Contains("The surface refuses the new device.", failed.Message, StringComparison.Ordinal);
            Assert.Equal(LoseableDevice.NothingLive, second.Live);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task AVfxPreviewCarriesOverToTheNextSession()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin], Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            var system = app.World.Spawn(CoreComponents.Transform.Init(), ParticlePlugin.ParticleSystem.Init(("effect", app.Assets.Create("icicle.vfx:teardown/preview.vfx", VfxAsset.ParseToml(Vfx)))));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "particles.preview", new JsonObject { ["entity"] = system.Raw, ["time"] = 0.5, ["playing"] = false });

            host.CurrentDevice!.TriggerLost();
            await RebuildAsync(app);

            var preview = app.World.GetObjectResource<ParticleRuntime>(ParticleRuntime.Resource)!.Preview;
            Assert.Equal((true, system, false, 0.5), (preview.Active, preview.Entity, preview.Playing, preview.Time));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    // The World never learns of the loss: a run that loses its device ends in the same World and picture as one that steps as often without.
    [Theory]
    [InlineData("icicle.forwardPlus")]
    [InlineData("icicle.visibilityBuffer")]
    [InlineData("icicle.2d")]
    public async Task ARunThatLosesItsDeviceMatchesAControlRunInWorldHashAndScreenshot(string plugin)
    {
        async Task<(int Steps, string Hash, byte[] Pixels)> RunAsync(int? controlSteps)
        {
            using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
            using var host = new LoseableGpuHost(gpu);
            var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin], Host: host));
            await app.StartAsync();
            try
            {
                await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
                Populate(app, plugin);
                var steps = 0;
                app.Step(1.0 / 60.0);
                steps++;
                await CallRpcAsync(app, "render.ready");
                if (controlSteps is { } n)
                {
                    for (; steps < n; steps++) app.Step(1.0 / 60.0);
                }
                else
                {
                    host.CurrentDevice!.TriggerLost();
                    var generation = Renderer.Of(app).Session.Generation;
                    while (Renderer.Of(app) is var r && (r.Session.Generation == generation || r.Rebuilding))
                    {
                        Assert.True(steps < 200, "The render side did not rebuild after the device loss.");
                        app.Step(1.0 / 60.0);
                        steps++;
                        await Task.Delay(10);
                    }
                    await CallRpcAsync(app, "render.ready");
                    app.Step(1.0 / 60.0);
                    steps++;
                }
                await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "shot.png" });
                return (steps, WorldHasher.Compute(app.World, h => app.Assets.GetInfo(h)?.Ref ?? string.Empty).Hash, host.Images["shot.png"].Pixels);
            }
            finally
            {
                await app.DisposeAsync();
            }
        }

        var lost = await RunAsync(controlSteps: null);
        var control = await RunAsync(lost.Steps);

        Assert.Equal(control.Hash, lost.Hash);
        Assert.Equal(control.Pixels, lost.Pixels);
    }
}
