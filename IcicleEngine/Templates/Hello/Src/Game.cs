using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Extract;

public static class Game
{
    /// <summary>Minimal WebGPU clear-screen example clearing the main window to sky blue.</summary>
    public static IPlugin CreatePlugin() => new PluginDefinition(
        "hello",
        requires:
        [
            PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 640, ["height"] = 360 }),
            RenderPlugins.Default,
        ],
        startSync: static (ctx, _) =>
        {
            var cam = CameraComponents.Camera2d(new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["clear"] = "color",
                ["clearColor"] = new float[] { 0.55f, 0.8f, 0.95f, 1f },
            });
            ctx.World.Spawn([.. cam, CoreComponents.Transform.Init(TransformData.Identity)]);
        });
}
