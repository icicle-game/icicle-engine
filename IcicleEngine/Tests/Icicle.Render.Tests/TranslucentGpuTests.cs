using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Features;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.Particles;
using Icicle.Render.Pools;
using Icicle.Render.Upscale;
using Icicle.Render.VisibilityBuffer;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class TranslucentGpuTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-translucent";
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

    private sealed class ReactiveCaptureHolder : IDisposable
    {
        public IGpuTexture? Reactive;

        public void Dispose()
        {
            Reactive?.Destroy();
            Reactive?.Dispose();
            Reactive = null;
        }
    }

    private sealed class ActionViewFeature(
        string id,
        Action<IGraphBuilder, ViewContext> setup,
        IReadOnlyList<string>? after = null,
        IReadOnlyList<string>? before = null) : IViewFeature
    {
        public string Id { get; } = id;
        public IReadOnlyList<string>? After { get; } = after;
        public IReadOnlyList<string>? Before { get; } = before;
        public void Setup(IGraphBuilder graph, ViewContext context) => setup(graph, context);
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

    private static (double R, double G, double B) RegionMeanRgb(RgbaImage img, int x0, int y0, int x1, int y1)
    {
        double r = 0, g = 0, b = 0;
        var n = 0;
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var i = (y * img.Width + x) * 4;
                r += img.Pixels[i];
                g += img.Pixels[i + 1];
                b += img.Pixels[i + 2];
                n++;
            }
        }
        return (r / n, g / n, b / n);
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

    private static float[] LookAtRotationQuat(Vector3 eye, Vector3 target)
    {
        var z = Vector3.Normalize(eye - target);
        var up = MathF.Abs(z.Y) > 0.99f ? Vector3.UnitX : Vector3.UnitY;
        var x = Vector3.Normalize(Vector3.Cross(up, z));
        var y = Vector3.Cross(z, x);
        var m = new Matrix4x4(
            x.X, x.Y, x.Z, 0f,
            y.X, y.Y, y.Z, 0f,
            z.X, z.Y, z.Z, 0f,
            0f, 0f, 0f, 1f);
        var q = Quaternion.CreateFromRotationMatrix(m);
        return [q.X, q.Y, q.Z, q.W];
    }

    [Fact]
    public async Task OpaqueOnlyScene_EmitsZeroTransparentPasses_OnBoth3dPaths()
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
            var box = app.Assets.Create("icicle.mesh:opaque_only_box", BakedMesh.FromMeshData(Primitives.CreateBox(1f, 1f, 1f)));
            var mat = app.Assets.Create("icicle.material:opaque_only_mat", MaterialData.Create(BuiltInShadingModels.Pbr));
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", box), ("material", mat)));

            var cam = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 4f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            foreach (var pathId in new[] { ForwardPlusRenderer.PathId, VisibilityBufferRenderer.PathId })
            {
                app.World.Insert(cam, CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
                app.Step(1.0 / 60.0);
                await CallRpcAsync(app, "render.ready");
                app.Step(1.0 / 60.0);

                var snap = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
                var passes = snap!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
                Assert.DoesNotContain(passes, id => id.Contains("transparent", StringComparison.OrdinalIgnoreCase));
                Assert.DoesNotContain(passes, id => id.Contains("visTransparent", StringComparison.OrdinalIgnoreCase));
                AssertNoFailedPipelines(app);
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task BackToFrontSort_FresnelSpecular_ZeroAlphaInvisible_Additive_AndUnlitToonBlend(string pathId)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            const int size = 64;
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = size, ["height"] = size });

            var quadMesh = app.Assets.Create("icicle.mesh:t_quad", BakedMesh.FromMeshData(Primitives.CreateQuad(3f, 3f)));
            var backdropMesh = app.Assets.Create("icicle.mesh:t_backdrop", BakedMesh.FromMeshData(Primitives.CreateQuad(10f, 10f)));

            var darkMat = app.Assets.Create("icicle.material:t_dark", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.05, 0.05, 0.05, 1.0),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                    ["roughnessFactor"] = JsonValue.Create(0.95),
                },
                new RenderState { DoubleSided = true }));

            var greenBackdropMat = app.Assets.Create("icicle.material:t_green_bg", MaterialData.Create(
                BuiltInShadingModels.Unlit,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.15, 0.55, 0.15, 1.0),
                },
                new RenderState { DoubleSided = true }));

            var redBlendMat = app.Assets.Create("icicle.material:t_red_blend", MaterialData.Create(
                BuiltInShadingModels.Unlit,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 0.0, 0.0, 0.5),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));

            var blueBlendMat = app.Assets.Create("icicle.material:t_blue_blend", MaterialData.Create(
                BuiltInShadingModels.Unlit,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.0, 0.0, 1.0, 0.5),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));

            // Clear dielectric glass: zero diffuse albedo, low alpha (0.1), low roughness (0.05) -> must preserve bright Fresnel specular.
            var glossyGlassMat = app.Assets.Create("icicle.material:t_glossy_glass", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.0, 0.0, 0.0, 0.1),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                    ["roughnessFactor"] = JsonValue.Create(0.05),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));

            // Zero-alpha glossy glass -> must suppress specular completely (no ghost rectangle).
            var zeroAlphaMat = app.Assets.Create("icicle.material:t_zero_alpha", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 1.0, 1.0, 0.0),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                    ["roughnessFactor"] = JsonValue.Create(0.05),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));

            var additiveRedMat = app.Assets.Create("icicle.material:t_add_red", MaterialData.Create(
                BuiltInShadingModels.Unlit,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.6, 0.0, 0.0, 0.5),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, Additive = true, DoubleSided = true }));

            var toonBlendMat = app.Assets.Create("icicle.material:t_toon_blend", MaterialData.Create(
                BuiltInShadingModels.Toon,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.1, 0.9, 0.9, 0.5),
                    ["shadeColorFactor"] = Vec(0.05, 0.4, 0.4),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));

            // Sun aligned along +Z (direct specular alignment for quad at z=0 seen from +Z).
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 2.0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("zenithColor", new[] { 0.02f, 0.02f, 0.02f }),
                ("horizonColor", new[] { 0.02f, 0.02f, 0.02f }),
                ("groundColor", new[] { 0.02f, 0.02f, 0.02f }),
                ("ambientIntensity", 0.2f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));

            var cam = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            // 1. Back-to-front sorting: red at z=0, blue at z=+1.
            var panelA = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", redBlendMat)));
            var panelB = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 1f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", blueBlendMat)));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "front.png" });
            var frontRgb = RegionMeanRgb(host.Images["front.png"], 24, 24, 40, 40);
            // From z=+5, blue (z=+1) is in front of red (z=0): blue dominates (B ~ 0.5, R ~ 0.25).
            Assert.True(frontRgb.B > frontRgb.R + 25.0,
                $"Expected front view (blue over red) B > R + 25 on {pathId}, got ({frontRgb.R:F1}, {frontRgb.G:F1}, {frontRgb.B:F1}).");

            // Move camera to opposite side (z=-4 looking toward +Z): red (z=0) is now in front of blue (z=+1).
            var flipQ = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);
            app.World.Insert(cam, CoreComponents.Transform.Init(
                ("translation", new[] { 0f, 0f, -4f }),
                ("rotation", new[] { flipQ.X, flipQ.Y, flipQ.Z, flipQ.W })));
            app.Step(1.0 / 60.0);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "back.png" });
            var backRgb = RegionMeanRgb(host.Images["back.png"], 24, 24, 40, 40);
            Assert.True(backRgb.R > backRgb.B + 25.0,
                $"Expected back view (red over blue) R > B + 25 on {pathId}, got ({backRgb.R:F1}, {backRgb.G:F1}, {backRgb.B:F1}).");

            // 2. Fresnel specular preservation on clear glossy glass vs zero-alpha invisibility.
            app.World.Despawn(panelB);
            app.World.Insert(cam, CoreComponents.Transform.Init(
                ("translation", new[] { 0f, 0f, 4f }),
                ("rotation", new[] { 0f, 0f, 0f, 1f })));
            var backdrop = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, -2f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", backdropMesh), ("material", darkMat)));

            // Baseline: zero-alpha glossy panel at z=0 -> must match dark backdrop with zero ghost reflection.
            app.World.Insert(panelA, MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", zeroAlphaMat)));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "zero_alpha.png" });
            var zeroRgb = RegionMeanRgb(host.Images["zero_alpha.png"], 28, 28, 36, 36);
            var bgCornerRgb = RegionMeanRgb(host.Images["zero_alpha.png"], 2, 2, 6, 6);
            Assert.True(Math.Abs(zeroRgb.R - bgCornerRgb.R) < 4.0 && Math.Abs(zeroRgb.G - bgCornerRgb.G) < 4.0,
                $"Expected alpha=0 panel invisible on {pathId}: center=({zeroRgb.R:F1},{zeroRgb.G:F1},{zeroRgb.B:F1}), corner=({bgCornerRgb.R:F1},{bgCornerRgb.G:F1},{bgCornerRgb.B:F1}).");

            // Clear glossy glass (alpha=0.1, roughness=0.05, albedo=0): must show bright Fresnel specular highlight!
            app.World.Insert(panelA, MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", glossyGlassMat)));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "glossy.png" });
            var glossyRgb = RegionMeanRgb(host.Images["glossy.png"], 30, 30, 33, 33);
            Assert.True(glossyRgb.R > 200.0 && glossyRgb.R > zeroRgb.R + 140.0 && glossyRgb.G > zeroRgb.G + 140.0,
                $"Expected clear glossy glass to preserve bright specular highlight on {pathId}: glossy=({glossyRgb.R:F1},{glossyRgb.G:F1},{glossyRgb.B:F1}), zero=({zeroRgb.R:F1},{zeroRgb.G:F1},{zeroRgb.B:F1}).");

            // 3. Additive blend strictly adds without darkening green backdrop.
            app.World.Insert(backdrop, MeshRendererComponents.MeshRenderer.Init(("mesh", backdropMesh), ("material", greenBackdropMat)));
            app.World.Insert(panelA, MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", additiveRedMat)));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "additive.png" });
            var addCenter = RegionMeanRgb(host.Images["additive.png"], 26, 26, 38, 38);
            var addCorner = RegionMeanRgb(host.Images["additive.png"], 2, 2, 6, 6);
            Assert.True(addCenter.R > addCorner.R + 40.0,
                $"Expected additive red panel to brighten R on {pathId}: center={addCenter}, corner={addCorner}.");
            Assert.True(addCenter.G >= addCorner.G - 3.0,
                $"Expected additive blend not to darken backdrop G on {pathId}: center={addCenter}, corner={addCorner}.");

            // 4. Toon AlphaMode.Blend renders and blends cleanly.
            app.World.Insert(panelA, MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", toonBlendMat)));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "toon_blend.png" });
            var toonCenter = RegionMeanRgb(host.Images["toon_blend.png"], 26, 26, 38, 38);
            Assert.True(toonCenter.B > addCorner.B + 30.0,
                $"Expected cyan toon blend panel to add B over green backdrop on {pathId}: center={toonCenter}, corner={addCorner}.");

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error on {pathId}: {err?.Message}");
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task ReactiveMaskWrittenAndOpaqueSceneDepthUntouched_WithTsrActive(string pathId)
    {
        const int size = 64;
        using var capture = new ReactiveCaptureHolder();
        const string captureFeatureId = "test.capture_translucent_reactive";
        var capturePlugin = new PluginDefinition(
            "test.translucentReactiveCapture",
            requires: [RenderPlugin.Plugin, ForwardPlusPlugin.Plugin, VisibilityBufferPlugin.Plugin],
            register:
            [
                RenderFeatureEntry.Define(
                    captureFeatureId,
                    _ => new ActionViewFeature(
                        captureFeatureId,
                        (g, _) =>
                        {
                            var rm = g.TryPublished<GraphTexture>(PublishedResources.ReactiveMask);
                            if (rm is null || capture.Reactive is null) return;
                            var dstRm = g.ImportTexture("capture.translucent.rm", capture.Reactive);
                            g.CopyPass(
                                "capture-translucent-reactive",
                                new PassDeclaration
                                {
                                    Reads = [GraphAccess.Read(rm.Value, GraphTextureUsage.CopySrc)],
                                    Writes = [GraphAccess.Write(dstRm, GraphTextureUsage.CopyDst)],
                                },
                                (enc, r) => enc.CopyTextureToTexture(
                                    new GpuTexelCopyTextureInfo { Texture = r.Texture(rm.Value) },
                                    new GpuTexelCopyTextureInfo { Texture = r.Texture(dstRm) },
                                    new GpuExtent3D((uint)size, (uint)size, 1)));
                            g.Output(dstRm);
                        },
                        after: [MotionVectorsFeature.FeatureId, "icicle.transparent", "icicle.visTransparent"],
                        before: [UpscaleFeature.FeatureId, CompositeFeature.FeatureId])),
            ],
            start: async (ctx, _, _) =>
            {
                var renderer = ctx.World.GetObjectResource<Renderer>(Renderer.Resource);
                if (renderer is null) return;
                await renderer.OnSession(r =>
                {
                    Renderer.EnableFeatureOnPaths(r, [ForwardPlusRenderer.PathId, VisibilityBufferRenderer.PathId], captureFeatureId);
                    capture.Reactive = r.Session.CreateTexture(new GpuTextureDescriptor
                    {
                        Label = "test.capture.translucent.rm",
                        Format = GpuTextureFormat.R8Unorm,
                        Size = new GpuExtent3D((uint)size, (uint)size, 1),
                        Usage = GpuTextureUsage.CopyDst | GpuTextureUsage.CopySrc,
                    });
                }).ConfigureAwait(false);
            });

        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin, capturePlugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = size, ["height"] = size });
            await CallRpcAsync(app, "render.set_upscaling", new JsonObject
            {
                ["enabled"] = true,
                ["backend"] = "tsr",
                ["renderScale"] = 1.0,
                ["sharpness"] = 0.0,
            });

            var wallMesh = app.Assets.Create("icicle.mesh:rm_wall", BakedMesh.FromMeshData(Primitives.CreateQuad(10f, 10f)));
            var glassMesh = app.Assets.Create("icicle.mesh:rm_glass", BakedMesh.FromMeshData(Primitives.CreateQuad(1.6f, 1.6f)));
            var wallMat = app.Assets.Create("icicle.material:rm_wall_mat", MaterialData.Create(BuiltInShadingModels.Pbr));
            var glassMat = app.Assets.Create("icicle.material:rm_glass_mat", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.3, 0.7, 1.0, 0.45),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                    ["roughnessFactor"] = JsonValue.Create(0.15),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, -2f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", wallMat)));
            var glass = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", glassMesh), ("material", glassMat)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 4f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var session = Renderer.Of(app).Session;
            session.Device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            var rmBytes = await session.ReadTextureAsync(capture.Reactive!);
            var centerRm = rmBytes[(size / 2) * size + (size / 2)];
            var edgeRm = rmBytes[4 * size + 4];
            Assert.True(centerRm > 30, $"Expected ReactiveMask > 30 on glass center on {pathId}, got {centerRm}.");
            Assert.Equal(0, edgeRm);

            // Disable jitter/upscaling and compare ViewMode.Depth with vs without glass -> SceneDepth must be bit-identical.
            await CallRpcAsync(app, "render.set_upscaling", new JsonObject { ["enabled"] = false });
            await CallRpcAsync(app, "render.set_view_mode", new JsonObject { ["mode"] = "depth" });
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "depth_with_glass.png" });

            app.World.Despawn(glass);
            app.Step(1.0 / 60.0);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "depth_no_glass.png" });

            Assert.Equal(host.Images["depth_no_glass.png"].Pixels, host.Images["depth_with_glass.png"].Pixels);

            var err = await session.Device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error on {pathId}: {err?.Message}");
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    /// <summary>A quad whose bind-pose vertices sit 20 units left of its Entity, with a Joint that brings them back to it.</summary>
    private static void SpawnShiftedSkinnedQuad(App app, MaterialData material, params float[] at)
    {
        var quad = Primitives.CreateQuad(2.5f, 2.5f);
        var positions = (float[])quad.Positions.Clone();
        for (var i = 0; i < positions.Length; i += 3) positions[i] -= 20f;
        var bounds = (float[])quad.Bounds.Clone();
        bounds[0] -= 20f;
        bounds[3] -= 20f;
        var clusterBounds = (float[])quad.ClusterBounds.Clone();
        for (var i = 0; i < clusterBounds.Length; i += 4) clusterBounds[i] -= 20f;
        var vCount = positions.Length / 3;
        var ibm = new float[16];
        ibm[0] = ibm[5] = ibm[10] = ibm[15] = 1f;
        var weights = new ushort[vCount * 4];
        for (var v = 0; v < vCount; v++) weights[v * 4] = 65535;
        var baked = BakedMesh.FromMeshData(quad with { Positions = positions, Bounds = bounds, ClusterBounds = clusterBounds }) with
        {
            Skin = new BakedSkin { Joints = ["j0"], InverseBindMatrices = ibm, SkeletonIndices = [0u] },
            Joints = new ushort[vCount * 4],
            Weights = weights,
        };
        float[] origin = at.Length == 3 ? at : [0f, 0f, 0f];
        var skeleton = app.World.Spawn(
            AnimationComponents.Skeleton.Init(),
            CoreComponents.Transform.Init(("translation", origin)));
        app.World.Spawn(
            AnimationComponents.Joint.Init(("skeleton", skeleton), ("index", 0u)),
            CoreComponents.Transform.Init(("translation", new[] { origin[0] + 20f, origin[1], origin[2] })));
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", origin)),
            MeshRendererComponents.MeshRenderer.Init(
                ("mesh", app.Assets.Create("icicle.mesh:shifted_skinned_quad", baked)),
                ("material", app.Assets.Create("icicle.material:shifted_skinned_quad", material))),
            AnimationComponents.SkinnedMesh.Init(("skeleton", skeleton)));
    }

    private static MaterialData ImageMaterial(AlphaMode alphaMode) => MaterialData.Create(
        BuiltInShadingModels.Unlit,
        new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorTexture"] = JsonValue.Create("icicle.image:1") },
        new RenderState { AlphaMode = alphaMode, DoubleSided = true });

    private static void SpawnImageCamera(App app, int order, string pathId = ForwardPlusRenderer.PathId, uint image = 1u) => app.World.Spawn(
        CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 4f })),
        CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
        CameraComponents.Camera.Init(
            ("path", pathId), ("order", order),
            ("target", "image"), ("image", image), ("width", 16u), ("height", 16u)));

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, AlphaMode.Blend)]
    [InlineData(ForwardPlusRenderer.PathId, AlphaMode.Opaque)]
    [InlineData(VisibilityBufferRenderer.PathId, AlphaMode.Opaque)]
    public async Task ASkinnedMeshPosedIntoViewReadsTheImageTargetItsMaterialSamples(string pathId, AlphaMode alphaMode)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
            Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
        SpawnShiftedSkinnedQuad(app, ImageMaterial(alphaMode));
        SpawnImageCamera(app, order: 0, pathId, image: 2u);
        SpawnImageCamera(app, order: 1);

        AssertSamplesImageTooEarly(app);
    }

    [Fact]
    public async Task ALocalShadowReadsTheImageTargetItsCutOutCasterSamples()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
        // Behind both Cameras and beside the light, so that only the light's shadow draws it.
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 10f })),
            MeshRendererComponents.MeshRenderer.Init(
                ("mesh", app.Assets.Create("icicle.mesh:cutout_caster", BakedMesh.FromMeshData(Primitives.CreateQuad(1f, 1f)))),
                ("material", app.Assets.Create("icicle.material:cutout_caster", ImageMaterial(AlphaMode.Mask)))));
        app.World.Spawn(LightingComponents.DirectionalLight.Init(("castShadows", 0u)));
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 8f })),
            LightingComponents.PointLight.Init(("intensity", 100f), ("range", 9f), ("castShadows", 1u)));
        SpawnImageCamera(app, order: 0, image: 2u);
        SpawnImageCamera(app, order: 1);

        AssertSamplesImageTooEarly(app);
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, -1, true)]
    [InlineData(ForwardPlusRenderer.PathId, 1, true)]
    [InlineData(ForwardPlusRenderer.PathId, -1, false)]
    [InlineData(VisibilityBufferRenderer.PathId, -1, true)]
    [InlineData(VisibilityBufferRenderer.PathId, -1, false)]
    public async Task AShadowOfACutOutThatShowsAnImageCanFallIntoTheViewThatRendersTheImage(string pathId, int order, bool local)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
            Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
        // Beside what the Camera sees, so that only a shadow pass draws it.
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })),
            MeshRendererComponents.MeshRenderer.Init(
                ("mesh", app.Assets.Create("icicle.mesh:cutout_caster", BakedMesh.FromMeshData(Primitives.CreateQuad(1f, 1f)))),
                ("material", app.Assets.Create("icicle.material:cutout_caster", ImageMaterial(AlphaMode.Mask)))));
        app.World.Spawn(LightingComponents.DirectionalLight.Init(("castShadows", local ? 0u : 1u)));
        if (local)
        {
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 7f })),
                LightingComponents.PointLight.Init(("intensity", 100f), ("range", 9f), ("castShadows", 1u)));
        }
        SpawnImageCamera(app, order, pathId);

        var device = Renderer.Of(app).Session.Device;
        device.PushErrorScope(GpuErrorFilter.Validation);
        for (var i = 0; i < 3; i++) app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);
        var error = await device.PopErrorScopeAsync();
        Assert.True(error is null, $"WebGPU validation error: {error?.Message}");
        AssertNoFailedPipelines(app);
    }

    private static void AssertSamplesImageTooEarly(App app)
    {
        var error = Assert.Throws<InvalidOperationException>(() =>
        {
            for (var i = 0; i < 3; i++) app.Step(1.0 / 60.0);
        });
        Assert.Contains("samples image 1", error.Message, StringComparison.Ordinal);
        Assert.Contains("before View", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ASkinnedMeshCanShowTheImageOfACameraThatDoesNotSeeIt()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
        SpawnShiftedSkinnedQuad(app, ImageMaterial(AlphaMode.Opaque), 0f, 0f, 30f);
        SpawnImageCamera(app, order: -1);

        for (var i = 0; i < 3; i++) app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);
        AssertNoFailedPipelines(app);
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, AlphaMode.Blend)]
    [InlineData(ForwardPlusRenderer.PathId, AlphaMode.Opaque)]
    [InlineData(VisibilityBufferRenderer.PathId, AlphaMode.Blend)]
    [InlineData(VisibilityBufferRenderer.PathId, AlphaMode.Opaque)]
    public async Task ASkinnedMeshPosedOutsideItsBindPoseBoundsIsDrawn(string pathId, AlphaMode alphaMode)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            const int size = 64;
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = size, ["height"] = size });

            SpawnShiftedSkinnedQuad(app, MaterialData.Create(
                BuiltInShadingModels.Unlit,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 0.15, 0.15, 0.65),
                },
                new RenderState { AlphaMode = alphaMode, DoubleSided = true }));

            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 4f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "skinned_glass.png" });

            var rgb = RegionMeanRgb(host.Images["skinned_glass.png"], 24, 24, 40, 40);
            Assert.True(rgb.R > 100.0 && rgb.R > rgb.B + 60.0,
                $"Expected the {alphaMode} skinned quad moved into the frustum to render red on {pathId}, got ({rgb.R:F1}, {rgb.G:F1}, {rgb.B:F1}).");

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error on {pathId}: {err?.Message}");
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task VisibilityBufferWithDdgiAndTranslucentGlass_ZeroValidationErrors_AndGlobalSdfSkipsGlass()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin, GiPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 48, ["height"] = 48 });

            var boxMesh = app.Assets.Create("icicle.mesh:gi_glass_box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var redWallMat = app.Assets.Create("icicle.material:gi_red_wall", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.1, 0.02, 0.02, 1.0),
                    ["emissiveFactor"] = Vec(6.0, 0.1, 0.1),
                    ["roughnessFactor"] = JsonValue.Create(0.95),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                }));
            var whiteWallMat = app.Assets.Create("icicle.material:gi_white_wall", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.85, 0.85, 0.85, 1.0),
                    ["roughnessFactor"] = JsonValue.Create(0.95),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                }));
            var glassPartitionMat = app.Assets.Create("icicle.material:gi_glass_partition", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.05, 0.15, 0.2, 0.2),
                    ["roughnessFactor"] = JsonValue.Create(0.08),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("zenithColor", new[] { 0f, 0f, 0f }),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("groundColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));

            // Bright red emissive wall at x=-2, matte white receiver wall at x=+1.6, and a translucent glass partition
            // right at x=0 between them! Because Global SDF skips AlphaMode.Blend, DDGI rays pass straight through glass.
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -2.2f, 1.2f, 0f }), ("scale", new[] { 0.5f, 4.0f, 6.0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", redWallMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 1.8f, 1.2f, 0f }), ("scale", new[] { 0.5f, 4.0f, 6.0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", whiteWallMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0.4f, 1.2f, 0f }), ("scale", new[] { 0.15f, 4.0f, 6.0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", glassPartitionMat)));

            var camEye = new Vector3(-0.6f, 1.2f, 0f);
            var camTarget = new Vector3(1.8f, 1.2f, 0f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { camEye.X, camEye.Y, camEye.Z }),
                    ("rotation", LookAtRotationQuat(camEye, camTarget))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", VisibilityBufferRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            app.World.InsertResource(
                GiPlugin.GlobalIllumination,
                ("enabled", 1u),
                ("preset", "test"),
                ("hysteresis", 0.4f),
                ("giIntensity", 1.5f),
                ("bounceIntensity", 0.5f));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            for (var i = 0; i < 8; i++) app.Step(1.0 / 60.0);

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"VisibilityBuffer + DDGI + Blend WebGPU validation error: {err?.Message}");
            AssertNoFailedPipelines(app);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "vb_ddgi_glass.png" });
            var rgb = RegionMeanRgb(host.Images["vb_ddgi_glass.png"], 12, 12, 35, 35);
            // Red emissive wall bounces through the glass partition onto the white wall, seen through the glass.
            Assert.True(rgb.R > 35.0 && rgb.R > rgb.B + 20.0,
                $"Expected red DDGI bounce through glass partition on VisibilityBuffer, got ({rgb.R:F1}, {rgb.G:F1}, {rgb.B:F1}).");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task TranslucentMeshes_ApplyLinearAndExp2DistanceFog_ForAlphaAndAdditiveBlend()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            const int size = 64;
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = size, ["height"] = size });

            var quadMesh = app.Assets.Create("icicle.mesh:fog_quad", BakedMesh.FromMeshData(Primitives.CreateQuad(8f, 8f)));
            var redBlendMat = app.Assets.Create("icicle.material:fog_red_blend", MaterialData.Create(
                BuiltInShadingModels.Unlit,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 0.0, 0.0, 0.8),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));
            var greenAdditiveMat = app.Assets.Create("icicle.material:fog_green_add", MaterialData.Create(
                BuiltInShadingModels.Unlit,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.0, 1.0, 0.0, 1.0),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, Additive = true, DoubleSided = true }));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("horizonColor", new[] { 0.1f, 0.2f, 0.8f }),
                ("ambientIntensity", 0f)));
            var postEnt = app.World.Spawn(LightingComponents.PostProcess.Init(
                ("tonemap", "none"),
                ("exposure", 0f),
                ("fogMode", "linear"),
                ("fogColor", new[] { 0.1f, 0.2f, 0.8f }),
                ("fogStart", 5f),
                ("fogEnd", 15f)));

            // Left panel: red alpha-blended at distance 20m (> fogEnd = 15m). Right panel: green additive at distance 20m.
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -4.5f, 0f, -15f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", redBlendMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { +4.5f, 0f, -15f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", greenAdditiveMat)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "fog_linear.png" });
            var imgLin = host.Images["fog_linear.png"];
            var leftLin = RegionMeanRgb(imgLin, 12, 24, 24, 40);
            var rightLin = RegionMeanRgb(imgLin, 40, 24, 52, 40);
            Assert.True(leftLin.B > leftLin.R + 60.0,
                $"Expected distant red translucent panel to blend into blue linear fog, got ({leftLin.R:F1}, {leftLin.G:F1}, {leftLin.B:F1}).");
            Assert.True(rightLin.B > rightLin.G + 40.0,
                $"Expected distant green additive panel to attenuate in linear fog, got ({rightLin.R:F1}, {rightLin.G:F1}, {rightLin.B:F1}).");

            // Switch to Exp2 fog: at distance 20m with density 0.25, fog_factor = 1 - exp(-25) ≈ 1.0.
            app.World.Insert(postEnt, LightingComponents.PostProcess.Init(
                ("tonemap", "none"),
                ("exposure", 0f),
                ("fogMode", "exp2"),
                ("fogColor", new[] { 0.1f, 0.2f, 0.8f }),
                ("fogDensity", 0.25f)));
            app.Step(1.0 / 60.0);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "fog_exp2.png" });
            var imgExp = host.Images["fog_exp2.png"];
            var leftExp = RegionMeanRgb(imgExp, 12, 24, 24, 40);
            var rightExp = RegionMeanRgb(imgExp, 40, 24, 52, 40);
            Assert.True(leftExp.B > leftExp.R + 60.0,
                $"Expected distant red translucent panel to blend into blue exp2 fog, got ({leftExp.R:F1}, {leftExp.G:F1}, {leftExp.B:F1}).");
            Assert.True(rightExp.B > rightExp.G + 40.0,
                $"Expected distant green additive panel to attenuate in exp2 fog, got ({rightExp.R:F1}, {rightExp.G:F1}, {rightExp.B:F1}).");

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error: {err?.Message}");
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData("linear")]
    [InlineData("exp2")]
    public async Task ParticlesFadeIntoDistanceFogLikeTranslucentMeshes(string fogMode)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: host));
        await app.StartAsync();
        try
        {
            const int size = 64;
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = size, ["height"] = size });
            var quad = app.Assets.Create("icicle.mesh:fog_particle_quad", BakedMesh.FromMeshData(Primitives.CreateQuad(5f, 5f)));

            // Left column: one mesh particle. Right column: the same quad as a translucent mesh, just as far away.
            void SpawnPair(string name, float y, float[] color, bool additive)
            {
                var effect = app.Assets.Create($"icicle.vfx:{name}", VfxAsset.ParseToml($"""
                    format = "icicle.vfx@1"
                    [[emitters]]
                    name = "quad"
                    capacity = 4
                    duration = 5.0
                    looping = false
                    [emitters.spawn]
                    rate = 0.0
                    [[emitters.spawn.bursts]]
                    time = 0.0
                    count = 1
                    cycles = 1
                    interval = 1.0
                    [emitters.shape]
                    kind = "point"
                    [emitters.init]
                    lifetime = [5.0, 5.0]
                    speed = [0.0, 0.0]
                    size = [1.0, 1.0]
                    rotation = [0.0, 0.0]
                    angularVelocity = [0.0, 0.0]
                    color = [{color[0]:0.0}, {color[1]:0.0}, {color[2]:0.0}, {color[3]:0.0}]
                    [emitters.render]
                    mode = "mesh"
                    mesh = "icicle.mesh:fog_particle_quad"
                    blend = "{(additive ? "additive" : "alpha")}"
                    lit = false
                    sortMode = "none"
                    """));
                app.World.Spawn(
                    CoreComponents.Transform.Init(("translation", new[] { -4.5f, y, -15f })),
                    ParticlePlugin.ParticleSystem.Init(("effect", effect), ("seed", 1u)));
                var material = app.Assets.Create($"icicle.material:{name}", MaterialData.Create(
                    BuiltInShadingModels.Unlit,
                    new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = Vec(color[0], color[1], color[2], color[3]) },
                    new RenderState { AlphaMode = AlphaMode.Blend, Additive = additive, DoubleSided = true }));
                app.World.Spawn(
                    CoreComponents.Transform.Init(("translation", new[] { 4.5f, y, -15f })),
                    MeshRendererComponents.MeshRenderer.Init(("mesh", quad), ("material", material)));
            }

            SpawnPair("fog_red", 4.5f, [1f, 0f, 0f, 0.8f], additive: false);
            SpawnPair("fog_green", -4.5f, [0f, 1f, 0f, 1f], additive: true);

            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"), ("horizonColor", new[] { 0.1f, 0.2f, 0.8f }), ("ambientIntensity", 0f)));
            ComponentInit Post(string mode) => LightingComponents.PostProcess.Init(
                ("tonemap", "none"), ("exposure", 0f), ("fogMode", mode), ("fogColor", new[] { 0.1f, 0.2f, 0.8f }),
                ("fogStart", 5f), ("fogEnd", 35f), ("fogDensity", 0.06f));
            var post = app.World.Spawn(Post("none"));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var particles = app.World.GetObjectResource<ParticleRuntime>(ParticleRuntime.Resource)!;
            particles.Renderer.WarmAllPipelines();
            await particles.ReadyAsync();

            async Task<((double R, double G, double B)[] Particles, (double R, double G, double B)[] Meshes)> ShootAsync(string path)
            {
                app.Step(1.0 / 60.0);
                await CallRpcAsync(app, "render.ready");
                app.Step(1.0 / 60.0);
                await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = path });
                var image = host.Images[path];
                return (
                    [RegionMeanRgb(image, 16, 16, 23, 23), RegionMeanRgb(image, 16, 41, 23, 48)],
                    [RegionMeanRgb(image, 41, 16, 48, 23), RegionMeanRgb(image, 41, 41, 48, 48)]);
            }

            var clear = await ShootAsync("clear.png");
            app.World.Insert(post, Post(fogMode));
            var fog = await ShootAsync("fog.png");
            for (var i = 0; i < 2; i++)
            {
                AssertSameColor(clear.Meshes[i], clear.Particles[i]);
                AssertSameColor(fog.Meshes[i], fog.Particles[i]);
            }
            Assert.True(clear.Particles[0].R - fog.Particles[0].R > 40.0, $"Fog did not reach the red particle: {clear.Particles[0]} -> {fog.Particles[0]}.");
            Assert.True(clear.Particles[1].G - fog.Particles[1].G > 40.0, $"Fog did not reach the green particle: {clear.Particles[1]} -> {fog.Particles[1]}.");
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }

        static void AssertSameColor((double R, double G, double B) mesh, (double R, double G, double B) particle) =>
            Assert.True(
                Math.Abs(mesh.R - particle.R) <= 2.0 && Math.Abs(mesh.G - particle.G) <= 2.0 && Math.Abs(mesh.B - particle.B) <= 2.0,
                $"The mesh is {mesh}, the particle {particle}.");
    }
}
