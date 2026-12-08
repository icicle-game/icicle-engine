using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Particles;
using Icicle.Render.Pools;
using Icicle.Render.VisibilityBuffer;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class AutoExposureAndIblGpuTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-ae-ibl";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu { get; } = gpu;
        public string GpuBackend => "vulkan-llvmpipe";
        public Dictionary<string, RgbaImage> Images { get; } = new(StringComparer.Ordinal);

        public Func<string, RgbaImage, Task> WriteImageAsync => (path, image) =>
        {
            Images[path] = image;
            return Task.CompletedTask;
        };
    }

    private static async Task<JsonNode?> CallRpcAsync(App app, string methodId, JsonObject? parameters = null)
    {
        var entry = app.Registry.GetEntry(InspectionMethodDefinition.Kind, methodId)
            ?? throw new InvalidOperationException($"RPC method \"{methodId}\" is not registered.");
        return await entry.Value.InvokeAsync(parameters ?? new JsonObject(), new InspectionContext(app, new InspectionConnection()));
    }

    private static JsonArray Vec(params double[] values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create(v));
        return arr;
    }

    private static MaterialData EmissiveOnlyMaterial(float r, float g, float b) =>
        MaterialData.Create(
            BuiltInShadingModels.Pbr,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
            {
                ["baseColorFactor"] = Vec(0.0, 0.0, 0.0, 1.0),
                ["metallicFactor"] = JsonValue.Create(1.0),
                ["roughnessFactor"] = JsonValue.Create(1.0),
                ["emissiveFactor"] = Vec(r, g, b),
            });

    private static byte PixelMaxRgb(RgbaImage img, int x, int y)
    {
        var i = (y * img.Width + x) * 4;
        return Math.Max(img.Pixels[i], Math.Max(img.Pixels[i + 1], img.Pixels[i + 2]));
    }

    private static void AssertNoFailedPipelines(App app)
    {
        var renderer = Renderer.Of(app);
        foreach (var (key, pipe) in renderer.Session.Pipelines.Entries())
        {
            Assert.True(
                pipe.Status != PipelineStatus.Failed,
                $"Pipeline {key} failed: {string.Join("; ", pipe.Diagnostics.Select(d => d.Message))}");
        }
    }

    [Fact]
    public async Task ExposureBeforeBloom_AppliesExposureBeforeThresholdAndAddsBloomAfterExposure()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });
            var boxMesh = app.Assets.Create("icicle.mesh:ae_box", BakedMesh.FromMeshData(Primitives.CreateBox(0.35f, 0.35f, 0.35f)));
            var dimMat = app.Assets.Create("icicle.material:dim_emissive", EmissiveOnlyMaterial(0.5f, 0.5f, 0.5f));
            var brightMat = app.Assets.Create("icicle.material:bright_emissive", EmissiveOnlyMaterial(4.0f, 4.0f, 4.0f));

            // Disable sun light so cube radiance equals emissiveFactor exactly.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f)));

            var cube = app.World.Spawn(
                CoreComponents.Transform.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", dimMat)));

            var cam = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
            Assert.True(app.World.Alive(cam));

            // Case A: radiance 0.5 + exposure +2.0 EV -> exposed = 2.0 > threshold 1.0 => MUST produce bloom halo.
            var post = app.World.Spawn(LightingComponents.PostProcess.Init(
                ("tonemap", "none"),
                ("exposure", 2.0f),
                ("bloomEnabled", 1u),
                ("bloomThreshold", 1.0f),
                ("bloomIntensity", 1.0f),
                ("bloomKnee", 0.0f)));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "case_a.png" });
            var imgA = host.Images["case_a.png"];
            // Center hits the cube (should be saturated bright); halo sample outside the cube silhouette must glow.
            Assert.True(PixelMaxRgb(imgA, 32, 32) >= 240, $"Expected bright cube center in case A, got {PixelMaxRgb(imgA, 32, 32)}");
            var haloA = Math.Max(PixelMaxRgb(imgA, 20, 32), PixelMaxRgb(imgA, 44, 32));
            Assert.True(haloA >= 12, $"Expected bloom halo when exposed radiance (2.0) > threshold (1.0), got {haloA}");

            // Case B: radiance 4.0 + exposure -3.0 EV -> exposed = 0.5 < threshold 1.0 => MUST NOT produce bloom halo.
            app.World.Insert(cube, MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", brightMat)));
            app.World.Insert(post, LightingComponents.PostProcess.Init(
                ("tonemap", "none"),
                ("exposure", -3.0f),
                ("bloomEnabled", 1u),
                ("bloomThreshold", 1.0f),
                ("bloomIntensity", 1.0f),
                ("bloomKnee", 0.0f)));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "case_b.png" });
            var imgB = host.Images["case_b.png"];
            var haloB = Math.Max(PixelMaxRgb(imgB, 20, 32), PixelMaxRgb(imgB, 44, 32));
            Assert.True(haloB <= 2, $"Expected no bloom halo when exposed radiance (0.5) < threshold (1.0), got {haloB}");

            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task BloomPrefilter_HighHdrRadianceWithPositiveExposureDoesNotOverflowToNanBlackAcrossTonemappers()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });
            var boxMesh = app.Assets.Create("icicle.mesh:bloom_overflow_box", BakedMesh.FromMeshData(Primitives.CreateBox(0.35f, 0.35f, 0.35f)));
            var extremeMat = app.Assets.Create("icicle.material:extreme_hdr", EmissiveOnlyMaterial(25000.0f, 25000.0f, 25000.0f));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f)));
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", extremeMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var post = app.World.Spawn(LightingComponents.PostProcess.Init(
                ("tonemap", "pbrNeutral"),
                ("exposure", 4.0f),
                ("bloomEnabled", 1u),
                ("bloomThreshold", 1.0f),
                ("bloomIntensity", 0.5f),
                ("bloomKnee", 0.2f)));

            foreach (var tm in new[] { "pbrNeutral", "aces", "reinhard" })
            {
                app.World.Insert(post, LightingComponents.PostProcess.Init(
                    ("tonemap", tm),
                    ("exposure", 4.0f),
                    ("bloomEnabled", 1u),
                    ("bloomThreshold", 1.0f),
                    ("bloomIntensity", 0.35f),
                    ("bloomKnee", 0.2f)));

                app.Step(1.0 / 60.0);
                await CallRpcAsync(app, "render.ready");
                app.Step(1.0 / 60.0);
                await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"bloom_hdr_{tm}.png" });
                var img = host.Images[$"bloom_hdr_{tm}.png"];

                // Every pixel on the bright cube and its bloom halo must stay bright (zero NaN/black-collapse pixels).
                byte minCore = 255;
                for (var y = 28; y <= 36; y++)
                    for (var x = 28; x <= 36; x++)
                        minCore = Math.Min(minCore, PixelMaxRgb(img, x, y));

                byte minHalo = 255;
                for (var y = 20; y <= 44; y++)
                    for (var x = 20; x <= 44; x++)
                        minHalo = Math.Min(minHalo, PixelMaxRgb(img, x, y));

                Assert.True(minCore >= 220, $"[{tm}] Expected bright cube core without NaN black collapse, got minCore={minCore}");
                Assert.True(minHalo >= 40, $"[{tm}] Expected clean bright bloom halo without NaN black collapse, got minHalo={minHalo}");
            }

            // Verify prefilter caps post-exposure radiance to <= 16000 so 4 additive Rgba16Float upsample levels never overflow 65504:
            // exposure -1 EV gives 12500 (< 16000); exposure +4 EV gives 400000 and must clamp to 16000 (~1.28x, NOT 65504/+Inf).
            static double SrgbByteToLinear(byte b)
            {
                var s = b / 255.0;
                return s <= 0.04045 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
            }

            app.World.Insert(post, LightingComponents.PostProcess.Init(
                ("tonemap", "none"),
                ("exposure", -1.0f),
                ("bloomEnabled", 1u),
                ("bloomThreshold", 1.0f),
                ("bloomIntensity", 0.00001f),
                ("bloomKnee", 0.0f)));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "bloom_cap_ref.png" });
            var haloRefByte = PixelMaxRgb(host.Images["bloom_cap_ref.png"], 16, 32);

            app.World.Insert(post, LightingComponents.PostProcess.Init(
                ("tonemap", "none"),
                ("exposure", 4.0f),
                ("bloomEnabled", 1u),
                ("bloomThreshold", 1.0f),
                ("bloomIntensity", 0.00001f),
                ("bloomKnee", 0.0f)));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "bloom_cap_hi.png" });
            var haloHiByte = PixelMaxRgb(host.Images["bloom_cap_hi.png"], 16, 32);

            var haloRefLin = SrgbByteToLinear(haloRefByte);
            var haloHiLin = SrgbByteToLinear(haloHiByte);
            Assert.True(haloRefByte >= 30 && haloRefByte <= 220, $"Expected unsaturated reference bloom halo, got {haloRefByte}");
            Assert.True(haloHiByte > 0 && haloHiByte < 250, $"Expected finite bounded high-exposure bloom halo, got {haloHiByte}");
            var ratio = haloHiLin / Math.Max(haloRefLin, 1e-6);
            Assert.InRange(ratio, 1.10, 1.50);

            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task GpuAutoExposure_AdaptsBrightDownAndDarkUp_FreezesOnRedraw_AndEmitsZeroExtraPassesWhenDisabled()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });
            // Full-viewport backdrop box facing camera so every pixel has uniform controlled HDR radiance.
            var wallMesh = app.Assets.Create("icicle.mesh:ae_wall", BakedMesh.FromMeshData(Primitives.CreateBox(8f, 8f, 0.2f)));
            var midMat = app.Assets.Create("icicle.material:mid", EmissiveOnlyMaterial(0.18f, 0.18f, 0.18f));
            var brightMat = app.Assets.Create("icicle.material:bright16", EmissiveOnlyMaterial(16.0f, 16.0f, 16.0f));
            var darkMat = app.Assets.Create("icicle.material:dark005", EmissiveOnlyMaterial(0.05f, 0.05f, 0.05f));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f)));

            var wall = app.World.Spawn(
                CoreComponents.Transform.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", midMat)));

            var cam = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            // 1. Disabled autoExposure emits 0 auto-exposure passes.
            var post = app.World.Spawn(LightingComponents.PostProcess.Init(
                ("tonemap", "none"),
                ("exposure", 0f),
                ("bloomEnabled", 0u),
                ("autoExposure", 0u)));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            var snapDisabled = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
            var disabledPassIds = snapDisabled!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
            Assert.DoesNotContain(disabledPassIds, id => id.Contains("auto_exposure", StringComparison.Ordinal));

            // 2. Enable autoExposure on mid-gray scene (0.18) to establish baseline history.
            app.World.Insert(post, LightingComponents.PostProcess.Init(
                ("tonemap", "reinhard"),
                ("exposure", 0f),
                ("bloomEnabled", 0u),
                ("autoExposure", 1u),
                ("autoExposureMinEv", -6f),
                ("autoExposureMaxEv", 6f),
                ("autoExposureSpeedUp", 3f),
                ("autoExposureSpeedDown", 3f)));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            var snapEnabled = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
            var enabledPassIds = snapEnabled!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
            Assert.Contains(enabledPassIds, id => id.Contains("auto_exposure_histogram", StringComparison.Ordinal));
            Assert.Contains(enabledPassIds, id => id.Contains("auto_exposure_adapt", StringComparison.Ordinal));

            // 3. Switch to bright HDR scene (16.0): starts bright, freezes during Redraw, adapts down over steps.
            app.World.Insert(wall, MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", brightMat)));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "bright_early.png" });
            var brightEarly = PixelMaxRgb(host.Images["bright_early.png"], 32, 32);

            // Redraw multiple times (!Advances): adapted exposure must freeze identically.
            for (var i = 0; i < 10; i++) app.Redraw();
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "bright_redraw.png" });
            var brightRedraw = PixelMaxRgb(host.Images["bright_redraw.png"], 32, 32);
            Assert.Equal(brightEarly, brightRedraw);

            for (var i = 0; i < 60; i++) app.Step(1.0 / 30.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "bright_adapted.png" });
            var brightAdapted = PixelMaxRgb(host.Images["bright_adapted.png"], 32, 32);
            Assert.True(
                brightAdapted + 30 < brightEarly,
                $"Expected bright HDR scene to adapt down significantly (early={brightEarly}, adapted={brightAdapted})");
            Assert.InRange(brightAdapted, 90, 150);

            // 4. Switch to dark HDR scene (0.05): starts very dark, adapts up over steps.
            app.World.Insert(wall, MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", darkMat)));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "dark_early.png" });
            var darkEarly = PixelMaxRgb(host.Images["dark_early.png"], 32, 32);

            for (var i = 0; i < 60; i++) app.Step(1.0 / 30.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "dark_adapted.png" });
            var darkAdapted = PixelMaxRgb(host.Images["dark_adapted.png"], 32, 32);
            Assert.True(
                darkAdapted > darkEarly + 30,
                $"Expected dark HDR scene to adapt up significantly (early={darkEarly}, adapted={darkAdapted})");
            Assert.InRange(darkAdapted, 90, 150);

            // 5. Verify VisibilityBuffer path works cleanly with autoExposure (0 validation/pipeline errors).
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", VisibilityBufferRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "ae_vis.png" });
            Assert.InRange(PixelMaxRgb(host.Images["ae_vis.png"], 32, 32), 80, 160);

            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task GpuAutoExposure_RedrawAndScreenshotMatchStepNWindowPixelsWithoutLagOrDrift()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });
            var wallMesh = app.Assets.Create("icicle.mesh:ae_sync_wall", BakedMesh.FromMeshData(Primitives.CreateBox(8f, 8f, 0.2f)));
            var midMat = app.Assets.Create("icicle.material:ae_sync_mid", EmissiveOnlyMaterial(0.18f, 0.18f, 0.18f));
            var brightMat = app.Assets.Create("icicle.material:ae_sync_bright", EmissiveOnlyMaterial(16.0f, 16.0f, 16.0f));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f)));
            var wall = app.World.Spawn(
                CoreComponents.Transform.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", midMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
            app.World.Spawn(LightingComponents.PostProcess.Init(
                ("tonemap", "reinhard"),
                ("exposure", 0f),
                ("bloomEnabled", 0u),
                ("autoExposure", 1u),
                ("autoExposureMinEv", -6f),
                ("autoExposureMaxEv", 6f),
                ("autoExposureSpeedUp", 3f),
                ("autoExposureSpeedDown", 3f)));

            // Establish steady baseline history E_{N-1} at 0.18 luminance.
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            // Switch to bright HDR (16.0) and step with dt=0.25s so E_N diverges substantially from E_{N-1}.
            app.World.Insert(wall, MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", brightMat)));
            app.Step(0.25);

            var state = Renderer.StateOf(app);
            var stepPixels = await state.Session.ReadTextureAsync(state.Windows.GetOrThrow("main").LastTarget!);

            // Screenshot (!Advances) must reproduce Step N identically, not lag behind at E_{N-1}.
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "ae_step_n_shot.png" });
            var shotPixels = host.Images["ae_step_n_shot.png"].Pixels;
            Assert.Equal(stepPixels, shotPixels);

            // Repeated App.Redraw() calls must stay bit-exact with Step N and never drift.
            for (var i = 0; i < 6; i++)
                Assert.True(app.Redraw());
            var redrawWindowPixels = await state.Session.ReadTextureAsync(state.Windows.GetOrThrow("main").LastTarget!);
            Assert.Equal(stepPixels, redrawWindowPixels);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "ae_after_redraw_shot.png" });
            Assert.Equal(stepPixels, host.Images["ae_after_redraw_shot.png"].Pixels);

            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ZeroBindingIbl_ReflectsSkyZenithVsGroundOnSmoothVsRoughMetal_OnForwardPlusAndVisibilityBufferWithParticles()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 128, ["height"] = 64 });
            var sphereMesh = app.Assets.Create("icicle.mesh:ibl_sphere", BakedMesh.FromMeshData(Primitives.CreateSphere(0.75f, 24, 16)));
            var smoothMetal = app.Assets.Create("icicle.material:smooth_metal", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 1.0, 1.0, 1.0),
                    ["metallicFactor"] = JsonValue.Create(1.0),
                    ["roughnessFactor"] = JsonValue.Create(0.1),
                }));
            var roughMetal = app.Assets.Create("icicle.material:rough_metal", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 1.0, 1.0, 1.0),
                    ["metallicFactor"] = JsonValue.Create(1.0),
                    ["roughnessFactor"] = JsonValue.Create(0.9),
                }));

            // Zero direct sun so metallic spheres reflect only indirect IBL from SkyEnvironment.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f)));

            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "gradient"),
                ("zenithColor", new[] { 0.08f, 0.36f, 1.0f }),
                ("horizonColor", new[] { 0.45f, 0.55f, 0.65f }),
                ("groundColor", new[] { 0.14f, 0.04f, 0.02f }),
                ("ambientIntensity", 1.2f)));

            // Left sphere: smooth metal (roughness 0.1); Right sphere: rough metal (roughness 0.9).
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -1.0f, 0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", sphereMesh), ("material", smoothMetal)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 1.0f, 0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", sphereMesh), ("material", roughMetal)));

            // Active lit particle emitter in the same scene to stress WebGPU Core binding limits.
            var fx = app.Assets.Create("icicle.vfx:ibl_stress_fx", VfxAsset.ParseToml("""
                format = "icicle.vfx@1"
                [[emitters]]
                name = "sparks"
                capacity = 64
                looping = true
                [emitters.spawn]
                rate = 60.0
                [emitters.init]
                lifetime = [4.0, 4.0]
                size = [0.08, 0.08]
                [emitters.render]
                mode = "billboard"
                lighting = "lit"
                sortMode = "none"
                """));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 1.6f, -1.0f })),
                ParticlePlugin.ParticleSystem.Init(("effect", fx), ("seed", 11u)));

            var cam = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.6f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var rt = app.World.GetObjectResource<ParticleRuntime>(ParticleRuntime.Resource)!;
            await rt.ReadyAsync();

            static (byte R, byte G, byte B) PixelAt(RgbaImage img, int x, int y)
            {
                var i = (y * img.Width + x) * 4;
                return (img.Pixels[i], img.Pixels[i + 1], img.Pixels[i + 2]);
            }

            async Task VerifyPathAsync(string pathId, string shotName)
            {
                app.World.Insert(cam, CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
                for (var s = 0; s < 3; s++)
                {
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.ready");
                }
                app.Step(1.0 / 30.0);
                await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = shotName });
                var img = host.Images[shotName];

                // Left sphere center is around x=41, y=32 (radius ~16 px); right sphere around x=87, y=32.
                var smoothTop = PixelAt(img, 41, 22);
                var smoothBot = PixelAt(img, 41, 42);
                var roughTop = PixelAt(img, 87, 22);
                var roughBot = PixelAt(img, 87, 42);

                // Smooth metal reflects blue sky zenith on top and dark warm ground on bottom.
                Assert.True(smoothTop.B > smoothTop.R + 25, $"[{pathId}] Expected blue zenith on smooth top, got {smoothTop}");
                var smoothContrast = (smoothTop.B - smoothBot.B);
                var roughContrast = (roughTop.B - roughBot.B);
                Assert.True(smoothContrast > 50, $"[{pathId}] Expected strong top-vs-bottom reflection on smooth metal: top={smoothTop}, bot={smoothBot}");
                Assert.True(
                    smoothContrast > roughContrast + 15,
                    $"[{pathId}] Expected sharper IBL reflection on roughness=0.1 ({smoothContrast}: {smoothTop} vs {smoothBot}) than roughness=0.9 ({roughContrast}: {roughTop} vs {roughBot})");

                AssertNoFailedPipelines(app);
            }

            await VerifyPathAsync(ForwardPlusRenderer.PathId, "ibl_fp.png");
            await VerifyPathAsync(VisibilityBufferRenderer.PathId, "ibl_vb.png");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
