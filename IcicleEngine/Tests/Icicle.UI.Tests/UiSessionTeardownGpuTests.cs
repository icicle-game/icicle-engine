using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Tests;
using Icicle.Text;
using Icicle.WebGpu.Native;

namespace Icicle.UI.Tests;

[Collection("UiLlvmpipeGpu")]
public sealed class UiSessionTeardownGpuTests
{
    private static async Task<JsonNode?> CallRpcAsync(App app, string methodId, JsonObject? parameters = null)
    {
        var entry = app.Registry.GetEntry(InspectionMethodDefinition.Kind, methodId)
            ?? throw new InvalidOperationException($"RPC method \"{methodId}\" is not registered.");
        return await entry.Value.InvokeAsync(parameters ?? new JsonObject(), new InspectionContext(app, new InspectionConnection()));
    }

    [Fact]
    public async Task ALostSessionReleasesTheUiRendererAndGlyphAtlasBeforeTheNextSessionOpens()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default, HostInputPlugin.Instance, UiPlugin.Plugin], Host: host));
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
            GC.Collect();
            GC.WaitForPendingFinalizers();
            var live = $"layouts {device.ActiveLayouts}, pipeline layouts {device.ActivePipelineLayouts}, samplers {device.ActiveSamplers}, views {device.HeldViews}, pipelines {device.ActivePipelines}, shader modules {device.ActiveShaderModules}";
            Assert.Equal("layouts 0, pipeline layouts 0, samplers 0, views 0, pipelines 0, shader modules 0", live);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
