using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Particles;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Pools;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

/// <summary>What the methods and Plugins of Icicle.Render make of the values they are given.</summary>
[Collection("RenderLlvmpipeGpu")]
public sealed class RenderParamsTests
{
    [Fact]
    public async Task ABurstNamesItsEmitterByAWholeNumberInAnyForm()
    {
        await using var app = App.Create(new AppOptions([RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin, InspectionPlugin.Instance]));
        await app.StartAsync();
        var system = app.World.Spawn(ParticlePlugin.ParticleSystem.Init());
        var bursts = app.World.GetObjectResource<ParticleStepBuffer>(ParticleEcsPlugin.ParticleStepState)!;
        var rpc = app.Inspection.CreateDirectTransport();

        JsonNode[] forms = [JsonNode.Parse("1")!, JsonNode.Parse("1.0")!, 1, 1L, 1.0];
        foreach (var form in forms)
            await rpc.CallNodeAsync("particles.burst", new JsonObject { ["entity"] = system.Raw, ["emitter"] = form, ["count"] = 3 });
        await rpc.CallNodeAsync("particles.burst", new JsonObject { ["entity"] = system.Raw, ["emitter"] = "core", ["count"] = 3 });
        await rpc.CallNodeAsync("particles.burst", new JsonObject { ["entity"] = system.Raw, ["count"] = 3 });

        Assert.Equal([1, 1, 1, 1, 1, "core", null], bursts.PendingBursts.Select(static b => b.Emitter));
    }

    /// <summary>A drawn App with a box (Entity 0), a reflection probe (1), a particle system (2) and a Camera (3).</summary>
    private static async Task<App> NewAppAsync(IHost host)
    {
        var app = App.Create(new AppOptions([InspectionPlugin.Instance, PluginRef.From(RenderPlugin.Plugin, new JsonObject { ["width"] = 32, ["height"] = 32 }), RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin], Host: host));
        await app.StartAsync();
        var box = app.Assets.Create("icicle.mesh:test/box.mesh", BakedMesh.FromMeshData(Primitives.CreateBox(1f, 1f, 1f)));
        app.World.Spawn(CoreComponents.Transform.Init(), MeshRendererComponents.MeshRenderer.Init(("mesh", box)));
        app.World.Spawn(CoreComponents.Transform.Init(), LightingComponents.ReflectionProbe.Init());
        app.World.Spawn(CoreComponents.Transform.Init(), ParticlePlugin.ParticleSystem.Init());
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
            CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", 1f), ("near", 0.1f), ("far", 50f)),
            CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId)));
        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);
        return app;
    }

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private static readonly Dictionary<string, JsonObject> Samples = new()
    {
        ["render.pick"] = Json("""{"x":16,"y":16}"""),
        ["render.pick_rect"] = Json("""{"x":15,"y":15,"width":2,"height":2}"""),
        ["render.gpu_profiles"] = Json("""{"since":0,"limit":1}"""),
        ["render.thumbnail"] = Json("""{"ref":"icicle.mesh:test/box.mesh","size":16,"inline":"preview","file":false}"""),
        ["render.bounds"] = Json("""{"entities":[0]}"""),
        ["render.set_window_size"] = Json("""{"width":40,"height":30}"""),
        ["render.add_window"] = Json("""{"window":"extra","width":40,"height":30}"""),
        ["render.set_view_override"] = Json("""{"override":{"camera":3,"transform":{"translation":[0,0,5],"rotation":[0,0,0,1]},"projection":{"kind":"perspective","fovY":1,"near":1,"far":100}}}"""),
        ["render.set_view_mode"] = Json("""{"camera":3,"mode":"depth"}"""),
        ["render.set_grid"] = Json("""{"grid":{"plane":"xz","cell":2,"subdivisions":4}}"""),
        ["render.set_upscaling"] = Json("""{"camera":3,"enabled":true,"backend":"tsr","renderScale":1,"sharpness":1}"""),
        ["render.set_screen_layout"] = Json("""{"scale":2,"inset":{"top":1,"right":2,"bottom":3,"left":4}}"""),
        ["render.set_hidden"] = Json("""{"entities":[0]}"""),
        ["render.set_highlight"] = Json("""{"entities":[0],"order":1,"color":[1,0,0,1]}"""),
        ["render.debug_draw"] = Json("""
            {"layer":"test","shapes":[
              {"kind":"polyline","color":[1,0,0,1],"points":[[0,0,0],[1,0,0]],"width":2},
              {"kind":"arc","color":[1,0,0,1],"center":[0,0,0],"x":[1,0,0],"y":[0,1,0],"start":0,"end":1},
              {"kind":"mesh","color":[1,0,0,1],"positions":[[0,0,0],[1,0,0],[0,1,0]],"indices":[0,1,2]}]}
            """),
        ["render.set_path"] = Json("""{"id":"icicle.2d","features":[],"options":{"taps":2}}"""),
        ["render.bake_reflection_probes"] = Json("""{"entity":1,"faceSize":16}"""),
        ["render.clear_reflection_probes"] = Json("""{"entity":1}"""),
        ["lightmap.bake"] = Json("""{"bounces":1,"samples":1,"texelsPerUnit":1,"atlasSize":16,"intensity":2,"probeSpacing":2,"includeAllStatic":true}"""),
        ["lightmap.sample_probe"] = Json("""{"position":[0,0,0]}"""),
        ["particles.stats"] = Json("""{"entity":2}"""),
        ["particles.preview"] = Json("""{"entity":2,"time":3}"""),
        ["particles.burst"] = Json("""{"entity":2,"emitter":1,"count":3}"""),
    };

    [Fact]
    public async Task EveryMethodDoesTheSameForEveryFormOfANumber()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        await using var app = await NewAppAsync(host);
        ParamForms.AssertCovered(app, Samples.Keys, "render", "lightmap", "particles", "gi");

        var wrong = new List<string>();
        foreach (var (method, sample) in Samples)
        {
            // A second call can say that the first one did the work, such as a cached Thumbnail.
            await ParamForms.AnswerAsync(app, method, (JsonObject)sample.DeepClone());
            string? plain = null;
            foreach (var (form, parameters) in ParamForms.Of(sample))
            {
                if (method == "render.add_window") await CallRpcAsync(app, "render.remove_window", new JsonObject { ["window"] = "extra" });
                var answer = await ParamForms.AnswerAsync(app, method, parameters);
                var after = $"{answer} {await ParamForms.AnswerAsync(app, "render.view_info", [])} {Renderer.StateOf(app).ScreenLayouts.GetValueOrDefault("main")}";
                plain ??= after;
                if (after != plain) wrong.Add($"{method} with {form}: {after}, not {plain}");
                else if (answer.StartsWith("error", StringComparison.Ordinal)) wrong.Add($"{method}: its sample is refused: {answer}");
            }
        }
        Assert.True(wrong.Count == 0, string.Join('\n', wrong));
    }

    [Fact]
    public async Task AValueAMethodCannotHoldIsRefusedByItsKey()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        await using var app = await NewAppAsync(host);
        (string Method, string Params, string Path)[] calls =
        [
            ("render.pick", """{"x":4294967296,"y":1}""", "x"),
            ("render.pick_rect", """{"x":1,"y":1,"width":4294967298,"height":2}""", "width"),
            ("render.set_view_override", """{"override":{"transform":{"translation":[0,0,1e300],"rotation":[0,0,0,1]},"projection":{"kind":"perspective","near":1,"far":100}}}""", "override.transform.translation[2]"),
            ("render.set_grid", """{"grid":{"plane":"xz","cell":1e300}}""", "grid.cell"),
            ("render.set_highlight", """{"entities":[0],"color":[1,0,1e300,1]}""", "color[2]"),
            ("render.set_screen_layout", """{"scale":0}""", "scale"),
            ("render.set_screen_layout", """{"inset":{"left":1e300}}""", "inset.left"),
            ("render.debug_draw", """{"layer":"test","shapes":[{"kind":"polyline","color":[1,0,0,1],"points":[[0,0,0],[0,0]]}]}""", "shapes[0].points[1]"),
            ("render.debug_draw", """{"layer":"test","shapes":[{"kind":"polyline","color":[1,0,0,1],"points":[],"width":0}]}""", "shapes[0].width"),
            ("render.debug_draw", """{"layer":"test","shapes":[{"kind":"polyline","color":[1,0,0,1],"points":[],"with":2}]}""", "shapes[0].with"),
            ("render.debug_draw", """{"layer":"test","shapes":[{"kind":"mesh","color":[1,0,0,1],"positions":[[0,0,0]],"indices":[0,0,1]}]}""", "shapes[0].indices[2]"),
            ("render.thumbnail", """{"ref":"test/box.mesh"}""", "ref"),
            ("lightmap.sample_probe", """{"position":[0,1e300,0]}""", "position[1]"),
            ("particles.preview", """{"entity":2,"time":1e300}""", "time"),
        ];
        foreach (var (method, parameters, path) in calls)
        {
            var error = await Assert.ThrowsAsync<IcicleError>(() => CallRpcAsync(app, method, Json(parameters)));
            Assert.Equal((method, IcicleErrorCodes.InvalidParams, path), (method, error.Code, error.Path));
        }
    }

    [Fact]
    public async Task AReflectionProbeIsNamedLikeAnyEntity()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        await using var app = await NewAppAsync(host);
        app.World.Insert(new Entity(0), LightingComponents.ReflectionProbe.Init());
        app.World.Insert(new Entity(1), CoreComponents.SceneId, "hall");
        app.Step(1.0 / 60.0);
        JsonNode[] names = [0, "hall"];
        foreach (var name in names)
        {
            var baked = await CallRpcAsync(app, "render.bake_reflection_probes", new JsonObject { ["entity"] = name.DeepClone(), ["faceSize"] = 16 });
            Assert.Equal(1, baked!["bakedCount"]!.GetValue<int>());
            var cleared = await CallRpcAsync(app, "render.clear_reflection_probes", new JsonObject { ["entity"] = name.DeepClone() });
            Assert.Equal(1, cleared!["removed"]!.GetValue<int>());
        }
    }

    [Fact]
    public void DiscoverShowsTheValueAParamHasWhenItIsLeftOut()
    {
        var methods = App.Assemble([RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin]).Registry.GetEntries(InspectionMethodDefinition.Kind).ToDictionary(static e => e.Id, static e => e.Value.ParamsSchema);
        string? Default(string method, params string[] path) =>
            path.Aggregate((JsonNode?)methods[method], static (schema, name) => (schema!["items"] ?? schema)["properties"]![name])!["default"]?.ToJsonString();
        Assert.Equal(("\"main\"", "1", "10"), (Default("render.set_grid", "window"), Default("render.set_grid", "grid", "cell"), Default("render.set_grid", "grid", "subdivisions")));
        Assert.Equal(("128", "\"selection\"", "true"), (Default("render.thumbnail", "size"), Default("render.set_highlight", "layer"), Default("render.debug_draw", "shapes", "depthTest")));
    }

    [Theory]
    [InlineData("icicle.render", """{"width":"wide"}""", "width")]
    [InlineData("icicle.render", """{"heigth":720}""", "heigth")]
    [InlineData("icicle.assetResidency", """{"budgets":{"geometry":-1}}""", "budgets.geometry")]
    [InlineData("icicle.particles", """{"budget":0}""", "budget")]
    [InlineData("icicle.render", """{"width":5000000000}""", "width")]
    [InlineData("icicle.assetResidency", """{"budgets":{"geometry":1e300}}""", "budgets.geometry")]
    [InlineData("icicle.particles", """{"budget":1e300}""", "budget")]
    public void AConfigValueThatIsNoneRefusesTheApp(string id, string config, string path)
    {
        PluginDefinition[] plugins = [RenderPlugin.Plugin, AssetResidencyPlugin.Plugin];
        var error = Assert.Throws<AppBuildError>(() => App.Create(new AppOptions([PluginRef.From(plugins.Single(p => p.Name == id), Json(config)), RenderPlugins.Default, ParticlePlugin.Plugin, LightmapBakePlugin.Plugin])));
        Assert.Contains($"wrong: \"{path}\" ", error.Message, StringComparison.Ordinal);
    }
}
