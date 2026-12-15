using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class CaptureGpuTests
{
    private static async Task<JsonNode?> CallRpcAsync(App app, string methodId, JsonObject? parameters = null)
    {
        var entry = app.Registry.GetEntry(InspectionMethodDefinition.Kind, methodId)
            ?? throw new InvalidOperationException($"RPC method \"{methodId}\" is not registered.");
        return await entry.Value.InvokeAsync(parameters ?? new JsonObject(), new InspectionContext(app, new InspectionConnection()));
    }

    // A thumbnail of another size draws again instead of answering from its cache.
    private static JsonObject CaptureParams(string method, int thumbnailSize = 32) => method switch
    {
        "render.screenshot" => new JsonObject { ["path"] = "capture.png" },
        "render.pick" => new JsonObject { ["x"] = 16, ["y"] = 16 },
        "render.thumbnail" => new JsonObject { ["ref"] = "icicle.material:capture/red.mat", ["size"] = thumbnailSize, ["inline"] = "preview", ["file"] = false },
        "render.bake_reflection_probes" => new JsonObject { ["faceSize"] = 16 },
        _ => throw new ArgumentOutOfRangeException(nameof(method)),
    };

    // A forward+ camera at z = 3 looking at a half-unit cube at the origin, with a scene-baked reflection probe.
    private static async Task<(App App, Entity Cube)> StartSceneAsync(IRenderHost host, PluginDefinition? extra = null)
    {
        var app = App.Create(new AppOptions(
            Plugins: extra is null ? [RenderPlugins.Default] : [RenderPlugins.Default, extra],
            Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
        var mesh = app.Assets.Create("icicle.mesh:capture/cube.mesh", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
        var material = app.Assets.Create("icicle.material:capture/red.mat", MaterialData.Create(
            BuiltInShadingModels.Pbr,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(0.9, 0.2, 0.1, 1.0) }));
        var cube = app.World.Spawn(
            CoreComponents.Transform.Init(),
            MeshRendererComponents.MeshRenderer.Init(("mesh", mesh), ("material", material)));
        app.World.Spawn(
            CoreComponents.Transform.Init(),
            LightingComponents.ReflectionProbe.Init(("halfExtents", new[] { 4f, 4f, 4f })));
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
            CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)),
            CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);
        return (app, cube);
    }

    [Theory]
    [InlineData("render.screenshot", false)]
    [InlineData("render.thumbnail", true)]
    [InlineData("render.bake_reflection_probes", false)]
    public async Task ACaptureCalledOffTheSteppingThreadDrawsOnlyBetweenSteps(string method, bool addsGeometry)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new HdriAndReflectionProbeGpuTests.LoseableGpuHost(gpu);
        var hold = false;
        using var entered = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var holder = new PluginDefinition(
            "test.hold",
            register:
            [
                SystemDefinition.Define("test.hold", on: CoreSchedules.Update, run: _ =>
                {
                    if (!Volatile.Read(ref hold)) return;
                    entered.Set();
                    release.Wait();
                }),
            ]);
        var (app, _) = await StartSceneAsync(host, holder);
        try
        {
            var geometry = app.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)!.Geometry;
            var before = geometry.Stats().Bytes.Used;

            Volatile.Write(ref hold, true);
            var step = Task.Factory.StartNew(() => app.Step(1.0 / 60.0), TaskCreationOptions.LongRunning);
            entered.Wait();
            var capture = Task.Run(() => CallRpcAsync(app, method, CaptureParams(method)));
            var finishedInsideStep = await Task.WhenAny(capture, Task.Delay(TimeSpan.FromSeconds(2))) == capture;
            var duringStep = geometry.Stats().Bytes.Used;
            Volatile.Write(ref hold, false);
            release.Set();
            await step;
            await capture;

            Assert.False(finishedInsideStep, $"{method} drew while a Step on another thread was running");
            Assert.Equal(before, duringStep);
            Assert.Equal(addsGeometry, geometry.Stats().Bytes.Used > before);
        }
        finally
        {
            release.Set();
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("render.screenshot")]
    [InlineData("render.pick")]
    [InlineData("render.thumbnail")]
    [InlineData("render.bake_reflection_probes")]
    public async Task ACaptureWhoseDeviceIsLostMidDrawFailsBusy(string method)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new HdriAndReflectionProbeGpuTests.LoseableGpuHost(gpu);
        var (app, _) = await StartSceneAsync(host);
        try
        {
            // A first capture settles its pipelines, so the second draws once and only the check after the draw sees the loss.
            await CallRpcAsync(app, method, CaptureParams(method));
            var device = host.CurrentDevice!;
            device.OnCreateCommandEncoder = device.TriggerLost;

            var ex = await Assert.ThrowsAsync<IcicleError>(() => CallRpcAsync(app, method, CaptureParams(method, thumbnailSize: 48)));
            Assert.Equal(IcicleErrorCodes.Busy, ex.Code);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("render.screenshot")]
    [InlineData("render.pick")]
    [InlineData("render.bake_reflection_probes")]
    public async Task ACaptureLeavesTheGraphSnapshotOfTheLastFrameAsItWas(string method)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new HdriAndReflectionProbeGpuTests.LoseableGpuHost(gpu);
        var (app, _) = await StartSceneAsync(host);
        try
        {
            static string WithoutPipelines(JsonNode? snapshot)
            {
                var copy = snapshot!.DeepClone().AsObject();
                copy.Remove("pipelines");
                return copy.ToJsonString();
            }

            var before = WithoutPipelines(await CallRpcAsync(app, "render.graph_snapshot"));
            await CallRpcAsync(app, method, CaptureParams(method));
            Assert.Equal(before, WithoutPipelines(await CallRpcAsync(app, "render.graph_snapshot")));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task APickBetweenOtherCapturesHitsWhatTheLastFrameDrew()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new HdriAndReflectionProbeGpuTests.LoseableGpuHost(gpu);
        var (app, cube) = await StartSceneAsync(host);
        try
        {
            async Task AssertPickHitsCubeFrontAsync()
            {
                var hit = (await CallRpcAsync(app, "render.pick", CaptureParams("render.pick")))!.AsObject();
                Assert.Equal(cube.Raw, hit["entity"]!.GetValue<ulong>());
                Assert.InRange(hit["point"]![2]!.GetValue<double>(), 0.45, 0.55);
            }

            await CallRpcAsync(app, "render.screenshot", CaptureParams("render.screenshot"));
            await CallRpcAsync(app, "render.bake_reflection_probes", CaptureParams("render.bake_reflection_probes"));
            await AssertPickHitsCubeFrontAsync();
            app.Step(1.0 / 60.0);
            await AssertPickHitsCubeFrontAsync();
            await AssertPickHitsCubeFrontAsync();
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
