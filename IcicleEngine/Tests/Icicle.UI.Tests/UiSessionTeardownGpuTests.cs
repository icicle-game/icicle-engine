using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render;
using Icicle.Tests;
using Icicle.Text;
using Icicle.WebGpu.Native;

namespace Icicle.UI.Tests;

[Collection("UiLlvmpipeGpu")]
public sealed class UiSessionTeardownGpuTests
{
    [Fact]
    public async Task ALostSessionReleasesTheUiRendererAndGlyphAtlasBeforeTheNextSessionOpens()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, HostInputPlugin.Instance, UiPlugin.Plugin], Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 32 });
            app.World.Spawn([.. UiPlugin.UiHudCamera(), new ComponentInit(CoreComponents.Transform)]);
            app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!.SetWindowUi("main", new UiTree(new UiNode
            {
                Key = "label",
                Text = new UiText("Go", new TextStyle("ui", 12, 16)),
                Style = new UiStyle { Background = new UiColor(0.9, 0.2, 0.2, 1.0) },
            }, 64, 32));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            var device = host.CurrentDevice!;
            Assert.True(device.ActiveLabeled("icicle.ui.layout") > 0, "The UI drew nothing.");

            device.TriggerLost();
            app.Step(1.0 / 60.0);

            await Renderer.Of(app).Session.Pipelines.ReadyAsync();
            Assert.Equal(LoseableDevice.NothingLive, device.Live);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task AWindowUiIsNotReportedWhileTheSceneThatMayHaveItsCameraStillLoads()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var disk = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var level = AssetKindDefinition.DefineAsync<string>("test.level", async (_, _) =>
        {
            await disk.Task;
            return "level";
        });
        var files = MemoryAssetSource.FromText("test.disk", new Dictionary<string, string> { ["first.level"] = "level" });
        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, HostInputPlugin.Instance, UiPlugin.Plugin, new PluginDefinition("test", register: [level, files])], Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 32 });
        int Warnings() => app.Log.Read().Records.Count(static r => r.Message.Contains("no camera draws it", StringComparison.Ordinal));

        app.World.Resource<UiRuntime>().SetWindowUi("main", new UiNode { Key = "score", Text = new UiText("1", new TextStyle("ui", 12, 16)) });
        app.Assets.Load("test.level:first.level");
        for (var i = 0; i < 5; i++) app.Step(0.5);
        Assert.Equal(0, Warnings());

        // It came, and there still is no camera.
        disk.SetResult();
        await app.Assets.SettledAsync();
        app.Step(0.5);
        Assert.Equal(0, Warnings());
        for (var i = 0; i < 5; i++) app.Step(0.5);
        Assert.Equal(1, Warnings());
    }

    [Fact]
    public async Task AWindowUiThatNoCameraDrawsIsReportedOnce()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, HostInputPlugin.Instance, UiPlugin.Plugin], Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 32 });
        var ui = app.World.Resource<UiRuntime>();
        string[] Warnings() => [.. app.Log.Read().Records.Where(static r => r.Level == LogLevel.Warn && r.Message.Contains("no camera draws it", StringComparison.Ordinal)).Select(static r => r.Message)];

        ui.SetWindowUi("main", new UiNode { Key = "score", Text = new UiText("1", new TextStyle("ui", 12, 16)) });
        var surface = ui.WindowSurface("main");
        for (var i = 0; i < 5; i++) app.Step(0.5);
        Assert.Contains("\"main\"", Assert.Single(Warnings()), StringComparison.Ordinal);

        app.World.Spawn([.. UiPlugin.UiHudCamera(), new ComponentInit(CoreComponents.Transform)]);
        ui.SetWindowUi("main", new UiNode { Key = "score", Text = new UiText("2", new TextStyle("ui", 12, 16)) });
        for (var i = 0; i < 5; i++) app.Step(0.5);
        Assert.Single(Warnings());
        Assert.Same(surface, ui.WindowSurface("main"));
        Assert.Equal("2", ui.WindowSurface("main")!.Tree.Root.Text!.Text);
        await CallRpcAsync(app, "render.ready");
        app.Step(0.5);
        Assert.True(host.CurrentDevice!.ActiveLabeled("icicle.ui.layout") > 0, "The UI drew nothing.");
        Assert.Single(Warnings());

        // A window that shows nothing, as a hidden Panel of the Editor, lacks no camera.
        await CallRpcAsync(app, "render.set_enabled", new JsonObject { ["window"] = "main", ["enabled"] = false });
        for (var i = 0; i < 5; i++) app.Step(0.5);
        Assert.Single(Warnings());
    }
}
