using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.Particles;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.Render.VisibilityBuffer;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class LocalShadowAtlasGpuTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-local-shadow";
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

    private static double RegionMeanLuma(RgbaImage img, int x0, int y0, int x1, int y1)
    {
        double sum = 0;
        var n = 0;
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var i = (y * img.Width + x) * 4;
                sum += 0.2126 * img.Pixels[i] + 0.7152 * img.Pixels[i + 1] + 0.0722 * img.Pixels[i + 2];
                n++;
            }
        }
        return sum / n;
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
        var up = MathF.Abs(z.Y) > 0.99f ? Vector3.UnitZ : Vector3.UnitY;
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

    private static uint CreateMatteWhiteMaterial(App app, string id) =>
        app.Assets.Create(id, MaterialData.Create(
            BuiltInShadingModels.Pbr,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
            {
                ["baseColorFactor"] = Vec(0.9, 0.9, 0.9, 1.0),
                ["metallicFactor"] = JsonValue.Create(0.0),
                ["roughnessFactor"] = JsonValue.Create(0.95),
            }));

    [Fact]
    public async Task ZeroLocalShadowCasters_EmitsZeroLocalShadowPasses_AndSingleLayerShadowMap_OnBoth3dPaths()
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
            var box = app.Assets.Create("icicle.mesh:ls_zero_box", BakedMesh.FromMeshData(Primitives.CreateBox(1f, 1f, 1f)));
            var mat = CreateMatteWhiteMaterial(app, "icicle.material:ls_zero_mat");

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", box), ("material", mat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 4f, 0f }), ("rotation", LookAtRotationQuat(new(0, 4, 0), Vector3.Zero))),
                LightingComponents.SpotLight.Init(("intensity", 25f), ("range", 12f)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 2f, 3f, 2f })),
                LightingComponents.PointLight.Init(("intensity", 15f), ("range", 12f)));

            var cam = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 2f, 5f }), ("rotation", LookAtRotationQuat(new(0, 2, 5), Vector3.Zero))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            foreach (var pathId in new[] { ForwardPlusRenderer.PathId, VisibilityBufferRenderer.PathId })
            {
                app.World.Insert(cam, CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
                app.Step(1.0 / 60.0);
                await CallRpcAsync(app, "render.ready");
                app.Step(1.0 / 60.0);

                var snap = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
                var passes = snap!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
                Assert.DoesNotContain(passes, id => id.Contains("localShadow", StringComparison.OrdinalIgnoreCase));

                var shadowRes = snap["resources"]!.AsArray()
                    .Select(r => r!.AsObject())
                    .Single(r => r["name"]!.GetValue<string>().EndsWith("/icicle.shadowMap", StringComparison.Ordinal));
                var sizeArr = shadowRes["size"]!.AsArray();
                Assert.Equal(2, sizeArr.Count); // 1-layer 2D depth map when 0 local casters
                AssertNoFailedPipelines(app);
            }

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error: {err?.Message}");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task SpotLightShadow_DarkensBlockedFloor_AndDisablingCastShadowsRemovesShadowAndPass(string pathId)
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

            var floorMesh = app.Assets.Create("icicle.mesh:ls_spot_floor", BakedMesh.FromMeshData(Primitives.CreateBox(16f, 0.2f, 16f)));
            var blockerMesh = app.Assets.Create("icicle.mesh:ls_spot_blocker", BakedMesh.FromMeshData(Primitives.CreateBox(1.5f, 0.8f, 2.5f)));
            var whiteMat = CreateMatteWhiteMaterial(app, "icicle.material:ls_spot_white");

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, -0.1f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", floorMesh), ("material", whiteMat)));
            // Blocker sits over the left half of the floor (x = -1.6), casting a shadow onto the floor around x = -2.2.
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -1.6f, 1.8f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", blockerMesh), ("material", whiteMat)));

            // Zero sun & zero ambient so ONLY the SpotLight illuminates the floor.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("zenithColor", new[] { 0f, 0f, 0f }),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("groundColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));

            var spotPos = new Vector3(0f, 6.0f, 0f);
            var spot = app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { spotPos.X, spotPos.Y, spotPos.Z }),
                    ("rotation", LookAtRotationQuat(spotPos, Vector3.Zero))),
                LightingComponents.SpotLight.Init(
                    ("color", new[] { 1f, 1f, 1f }),
                    ("intensity", 90f),
                    ("range", 18f),
                    ("innerAngle", 0.7f),
                    ("outerAngle", 0.95f),
                    ("castShadows", 1u)));

            // Camera looks obliquely at the floor from front-low so the blocker is above the lower floor strip we sample.
            var camEye = new Vector3(0f, 2.4f, 5.5f);
            var camTarget = new Vector3(0f, 0f, -1.2f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { camEye.X, camEye.Y, camEye.Z }),
                    ("rotation", LookAtRotationQuat(camEye, camTarget))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            var snapOn = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
            var passesOn = snapOn!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
            var expectedPass = pathId == VisibilityBufferRenderer.PathId ? "visLocalShadow" : "localShadow";
            Assert.Contains(passesOn, id => id.EndsWith($"/{expectedPass}", StringComparison.Ordinal));
            var shadowResOn = snapOn["resources"]!.AsArray()
                .Select(r => r!.AsObject())
                .Single(r => r["name"]!.GetValue<string>().EndsWith("/icicle.shadowMap", StringComparison.Ordinal));
            Assert.Equal(3, shadowResOn["size"]!.AsArray().Count);
            Assert.Equal(2UL, shadowResOn["size"]!.AsArray()[2]!.GetValue<ulong>());

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "spot_on.png" });
            var imgOn = host.Images["spot_on.png"];
            // Lower half shows floor: left side (under blocker) is shadowed, right side (symmetric +X) is directly lit.
            var shadowedOn = RegionMeanLuma(imgOn, 8, 42, 18, 52);
            var litOn = RegionMeanLuma(imgOn, 45, 42, 55, 52);
            Assert.True(litOn > 80.0 && litOn > shadowedOn * 3.0 + 40.0,
                $"[{pathId}] Expected SpotLight shadow to darken blocked floor: shadowed={shadowedOn:F1}, lit={litOn:F1}.");

            // Turning castShadows = 0 removes both the localShadow pass and the shadow on the floor.
            app.World.Insert(spot, LightingComponents.SpotLight.Init(
                ("color", new[] { 1f, 1f, 1f }),
                ("intensity", 90f),
                ("range", 18f),
                ("innerAngle", 0.7f),
                ("outerAngle", 0.95f),
                ("castShadows", 0u)));
            app.Step(1.0 / 60.0);
            app.Step(1.0 / 60.0);

            var snapOff = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
            var passesOff = snapOff!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
            Assert.DoesNotContain(passesOff, id => id.Contains("localShadow", StringComparison.OrdinalIgnoreCase));

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "spot_off.png" });
            var imgOff = host.Images["spot_off.png"];
            var unshadowedLeft = RegionMeanLuma(imgOff, 8, 42, 18, 52);
            var unshadowedRight = RegionMeanLuma(imgOff, 45, 42, 55, 52);
            Assert.True(unshadowedLeft > shadowedOn + 60.0 && Math.Abs(unshadowedLeft - unshadowedRight) < 15.0,
                $"[{pathId}] Expected disabling castShadows to restore symmetric lighting: left={unshadowedLeft:F1}, right={unshadowedRight:F1}, prevShadow={shadowedOn:F1}.");

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"[{pathId}] WebGPU validation error: {err?.Message}");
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
    public async Task LongRangeSpotLightShadow_DoesNotDropOutAtMidRangeDepth(string pathId)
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

            var wallMesh = app.Assets.Create("icicle.mesh:ls_far_wall", BakedMesh.FromMeshData(Primitives.CreateBox(8f, 5f, 0.1f)));
            var occluderMesh = app.Assets.Create("icicle.mesh:ls_far_occ", BakedMesh.FromMeshData(Primitives.CreateBox(0.6f, 1.5f, 0.05f)));
            var whiteMat = CreateMatteWhiteMaterial(app, "icicle.material:ls_far_white");

            // Wall front face at z = -30.0m (d = 30m from SpotLight at origin); occluder at d = 28.5m covering x in [-1.35, -0.15].
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, -30.1f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", whiteMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -0.75f, 0f, -28.5f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", occluderMesh), ("material", whiteMat)));

            // Zero sun & zero ambient so only the 50m-range SpotLight illuminates the wall.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("zenithColor", new[] { 0f, 0f, 0f }),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("groundColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));

            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { 0f, 0f, 0f }),
                    ("rotation", LookAtRotationQuat(Vector3.Zero, new(0f, 0f, -30f)))),
                LightingComponents.SpotLight.Init(
                    ("color", new[] { 1f, 1f, 1f }),
                    ("intensity", 3000f),
                    ("range", 50f),
                    ("innerAngle", 0.35f),
                    ("outerAngle", 0.55f),
                    ("castShadows", 1u)));

            // Camera sits between occluder (z = -28.5) and wall (z = -30.0) looking directly at wall center.
            var camEye = new Vector3(0f, 0f, -29.0f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { camEye.X, camEye.Y, camEye.Z }),
                    ("rotation", LookAtRotationQuat(camEye, new(0f, 0f, -30f)))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 2f), ("near", 0.1f), ("far", 60f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "far_spot.png" });
            var img = host.Images["far_spot.png"];
            var shadowedLeft = RegionMeanLuma(img, 8, 22, 20, 42);
            var litRight = RegionMeanLuma(img, 44, 22, 56, 42);
            Assert.True(litRight > 200.0 && shadowedLeft < 10.0,
                $"[{pathId}] Expected 50m SpotLight occluder at d=28.5m to shadow wall at d=30m without dropout or acne: shadowed={shadowedLeft:F1}, lit={litRight:F1}.");

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"[{pathId}] WebGPU validation error: {err?.Message}");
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
    public async Task PointLightShadow_DarkensDistinctCubeFaces_WithoutCrossTileBleeding(string pathId)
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

            var wallMesh = app.Assets.Create("icicle.mesh:ls_pt_wall", BakedMesh.FromMeshData(Primitives.CreateBox(8f, 5f, 0.2f)));
            var sideWallMesh = app.Assets.Create("icicle.mesh:ls_pt_side_wall", BakedMesh.FromMeshData(Primitives.CreateBox(0.2f, 5f, 8f)));
            var blockerMesh = app.Assets.Create("icicle.mesh:ls_pt_blocker", BakedMesh.FromMeshData(Primitives.CreateBox(0.35f, 0.35f, 0.35f)));
            var whiteMat = CreateMatteWhiteMaterial(app, "icicle.material:ls_pt_white");

            // -Z wall (Face 5) front face at z = -4.0; 0.7m cube at (0, 2, -1.8) casts ~1.9m shadow at wall center while sides stay lit.
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 2f, -4.2f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", whiteMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 2f, -1.8f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", blockerMesh), ("material", whiteMat)));

            // +X wall (Face 0) front face at x = +4.0; 0.7m cube at (+1.8, 2, 0) casts ~1.9m shadow at wall center while sides stay lit.
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 4.2f, 2f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", sideWallMesh), ("material", whiteMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 1.8f, 2f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", blockerMesh), ("material", whiteMat)));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("zenithColor", new[] { 0f, 0f, 0f }),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("groundColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 2f, 0f })),
                LightingComponents.PointLight.Init(
                    ("color", new[] { 1f, 1f, 1f }),
                    ("intensity", 60f),
                    ("range", 14f),
                    ("castShadows", 1u)));

            // View 1: look at -Z wall (Face 5) from slightly above blocker so center shadow & lit side are both visible.
            var cam = app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { 0f, 3.6f, -0.4f }),
                    ("rotation", LookAtRotationQuat(new(0f, 3.6f, -0.4f), new(0f, 2f, -4f)))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 2.2f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "pt_neg_z.png" });

            var negZ = host.Images["pt_neg_z.png"];
            var negZShadow = RegionMeanLuma(negZ, 28, 28, 36, 36);
            var negZLit = RegionMeanLuma(negZ, 4, 24, 12, 34);
            Assert.True(negZLit > 70.0 && negZLit > negZShadow * 3.0 + 35.0,
                $"[{pathId}] Expected PointLight -Z face shadow on back wall: shadow={negZShadow:F1}, lit={negZLit:F1}.");

            // View 2: look at +X wall (Face 0) from slightly above blocker so center shadow & lit side are both visible.
            app.World.Insert(cam, CoreComponents.Transform.Init(
                ("translation", new[] { 0.4f, 3.6f, 0f }),
                ("rotation", LookAtRotationQuat(new(0.4f, 3.6f, 0f), new(4f, 2f, 0f)))));
            app.Step(1.0 / 60.0);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "pt_pos_x.png" });

            var posX = host.Images["pt_pos_x.png"];
            var posXShadow = RegionMeanLuma(posX, 28, 28, 36, 36);
            var posXLit = RegionMeanLuma(posX, 4, 24, 12, 34);
            Assert.True(posXLit > 70.0 && posXLit > posXShadow * 3.0 + 35.0,
                $"[{pathId}] Expected PointLight +X face shadow on side wall: shadow={posXShadow:F1}, lit={posXLit:F1}.");

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"[{pathId}] WebGPU validation error: {err?.Message}");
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
    public async Task TranslucentBlendGlass_DoesNotCastHardOpaqueLocalShadow(string pathId)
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

            var floorMesh = app.Assets.Create("icicle.mesh:ls_glass_floor", BakedMesh.FromMeshData(Primitives.CreateBox(16f, 0.2f, 16f)));
            var panelMesh = app.Assets.Create("icicle.mesh:ls_glass_panel", BakedMesh.FromMeshData(Primitives.CreateBox(2.5f, 0.2f, 2.5f)));
            var whiteMat = CreateMatteWhiteMaterial(app, "icicle.material:ls_glass_white");
            var blendGlassMat = app.Assets.Create("icicle.material:ls_glass_blend", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.2, 0.6, 1.0, 0.35),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                    ["roughnessFactor"] = JsonValue.Create(0.1),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, -0.1f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", floorMesh), ("material", whiteMat)));

            // Place a large AlphaMode.Blend glass panel directly between the overhead SpotLight and the floor center.
            var glass = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 3.2f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", panelMesh), ("material", blendGlassMat)));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("zenithColor", new[] { 0f, 0f, 0f }),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("groundColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));

            var spotPos = new Vector3(0f, 6.0f, 0f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { spotPos.X, spotPos.Y, spotPos.Z }),
                    ("rotation", LookAtRotationQuat(spotPos, Vector3.Zero))),
                LightingComponents.SpotLight.Init(
                    ("color", new[] { 1f, 1f, 1f }),
                    ("intensity", 80f),
                    ("range", 18f),
                    ("innerAngle", 0.6f),
                    ("outerAngle", 0.9f),
                    ("castShadows", 1u)));

            // Camera stays low below the glass (y = 1.6) looking directly at the floor center (0, 0, 0).
            var camEye = new Vector3(0f, 1.6f, 3.8f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { camEye.X, camEye.Y, camEye.Z }),
                    ("rotation", LookAtRotationQuat(camEye, Vector3.Zero))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "with_glass.png" });
            var floorWithGlass = RegionMeanLuma(host.Images["with_glass.png"], 24, 24, 40, 40);

            // Swap the glass to opaque -> now it MUST cast a dark hard shadow (proving geometry is directly in the light beam!).
            app.World.Insert(glass, MeshRendererComponents.MeshRenderer.Init(("mesh", panelMesh), ("material", whiteMat)));
            app.Step(1.0 / 60.0);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "with_opaque.png" });
            var floorWithOpaque = RegionMeanLuma(host.Images["with_opaque.png"], 24, 24, 40, 40);

            Assert.True(floorWithGlass > 100.0 && floorWithGlass > floorWithOpaque * 3.0 + 60.0,
                $"[{pathId}] Expected AlphaMode.Blend glass not to cast hard local shadow (glass={floorWithGlass:F1}, opaque={floorWithOpaque:F1}).");

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"[{pathId}] WebGPU validation error: {err?.Message}");
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task VisibilityBuffer_WithDdgi_BlendGlass_LocalShadows_AndLitParticles_ZeroValidationErrors()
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

            var floorMesh = app.Assets.Create("icicle.mesh:ls_stress_floor", BakedMesh.FromMeshData(Primitives.CreateBox(12f, 0.2f, 12f)));
            var boxMesh = app.Assets.Create("icicle.mesh:ls_stress_box", BakedMesh.FromMeshData(Primitives.CreateBox(1f, 1f, 1f)));
            var whiteMat = CreateMatteWhiteMaterial(app, "icicle.material:ls_stress_white");
            var glassMat = app.Assets.Create("icicle.material:ls_stress_glass", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.2, 0.5, 0.9, 0.35),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                    ["roughnessFactor"] = JsonValue.Create(0.1),
                },
                new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));
            var litFx = app.Assets.Create("icicle.vfx:ls_stress_lit_fx", VfxAsset.ParseToml("""
                format = "icicle.vfx@1"
                [[emitters]]
                name = "smoke"
                capacity = 16
                duration = 5.0
                looping = true
                [emitters.spawn]
                rate = 0.0
                [[emitters.spawn.bursts]]
                time = 0.0
                count = 4
                cycles = 1
                interval = 1.0
                [emitters.shape]
                kind = "point"
                [emitters.init]
                lifetime = [5.0, 5.0]
                speed = [0.0, 0.0]
                size = [0.8, 0.8]
                rotation = [0.0, 0.0]
                angularVelocity = [0.0, 0.0]
                color = [1.0, 1.0, 1.0, 0.8]
                [emitters.render]
                mode = "billboard"
                blend = "alpha"
                lit = true
                sortMode = "none"
                """));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, -0.1f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", floorMesh), ("material", whiteMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -1.2f, 0.8f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", whiteMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 1.0f, 1.0f, 0.5f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", glassMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 1.2f, -0.5f })),
                ParticlePlugin.ParticleSystem.Init(("effect", litFx), ("seed", 7u)));

            // Sun + SpotLight(castShadows=1) + PointLight(castShadows=1) + DDGI + Blend Glass + Lit Particles simultaneously!
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 2f), ("castShadows", 1u)));
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { 0f, 5f, 0f }),
                    ("rotation", LookAtRotationQuat(new(0f, 5f, 0f), Vector3.Zero))),
                LightingComponents.SpotLight.Init(("intensity", 40f), ("range", 15f), ("castShadows", 1u)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 2.5f, 2.5f, 1.5f })),
                LightingComponents.PointLight.Init(("intensity", 30f), ("range", 12f), ("castShadows", 1u)));

            app.World.InsertResource(
                GiPlugin.GlobalIllumination,
                ("enabled", 1u),
                ("preset", "test"),
                ("hysteresis", 0.5f),
                ("giIntensity", 1.0f),
                ("bounceIntensity", 0.5f));

            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { 0f, 3.0f, 5.5f }),
                    ("rotation", LookAtRotationQuat(new(0f, 3.0f, 5.5f), Vector3.Zero))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", VisibilityBufferRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            for (var i = 0; i < 4; i++) app.Step(1.0 / 60.0);

            var snap = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
            var passes = snap!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
            Assert.Contains(passes, id => id.EndsWith("/visLocalShadow", StringComparison.Ordinal));
            Assert.Contains(passes, id => id.EndsWith("/visResolve", StringComparison.Ordinal));
            Assert.Contains(passes, id => id.EndsWith("/visTransparent", StringComparison.Ordinal));
            Assert.Contains(passes, id => id.EndsWith("/particles.render", StringComparison.Ordinal));

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU Core limit stress validation error: {err?.Message}");
            AssertNoFailedPipelines(app);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "stress.png" });
            var mean = RegionMeanLuma(host.Images["stress.png"], 8, 8, 40, 40);
            Assert.True(mean > 15.0, $"Expected non-black stress frame, got mean luma {mean:F1}.");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static double RegionMaxLuma(RgbaImage img, int x0, int y0, int x1, int y1)
    {
        double max = 0;
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var i = (y * img.Width + x) * 4;
                var luma = 0.2126 * img.Pixels[i] + 0.7152 * img.Pixels[i + 1] + 0.0722 * img.Pixels[i + 2];
                if (luma > max) max = luma;
            }
        }
        return max;
    }

    [Fact]
    public async Task PointLightShadow_OccludedWallAcrossCubeDiagonal_HasZeroBrightSeamLeak()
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

            // Vertical receiving wall at x = 4 spanning y in [2.0, 6.0] across the |x| == |y| cube-face diagonal at y = 4.
            // Blocker spans x in [0.8, 2.2], y in [0.8, 2.2], z in [-3, 3] (strictly outside the light at origin).
            var wallMesh = app.Assets.Create("icicle.mesh:ls_diag_wall", BakedMesh.FromMeshData(Primitives.CreateBox(0.1f, 2.0f, 2.5f)));
            var blockerMesh = app.Assets.Create("icicle.mesh:ls_diag_blocker", BakedMesh.FromMeshData(Primitives.CreateBox(0.7f, 0.7f, 3.0f)));
            var whiteMat = CreateMatteWhiteMaterial(app, "icicle.material:ls_diag_white");

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 4.1f, 4.0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", whiteMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 1.5f, 1.5f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", blockerMesh), ("material", whiteMat)));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("zenithColor", new[] { 0f, 0f, 0f }),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("groundColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                LightingComponents.PointLight.Init(
                    ("color", new[] { 1f, 1f, 1f }),
                    ("intensity", 250f),
                    ("range", 20f),
                    ("castShadows", 1u),
                    ("shadowBias", 0.08f)));

            var camEye = new Vector3(1.5f, 4.0f, 0f);
            var camTarget = new Vector3(4.0f, 4.0f, 0f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { camEye.X, camEye.Y, camEye.Z }),
                    ("rotation", LookAtRotationQuat(camEye, camTarget))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "point_diag.png" });
            var img = host.Images["point_diag.png"];
            var maxLuma = RegionMaxLuma(img, 4, 4, size - 5, size - 5);
            Assert.True(maxLuma < 8.0, $"Expected fully shadowed wall across |x|==|y| cube diagonal with zero bright seam leak, got max luma {maxLuma:F1}.");

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error: {err?.Message}");
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task SpotLightShadow_PacksPerLightTexelScaleForWideAndNarrowAngles_AndAvoidsWideAngleAcne()
    {
        // 1. Unit check: extracted light buffer packs exact per-light world_texel_per_meter into GpuLight.spot_outer.w.
        await using (var unitApp = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, VisibilityPlugin.Plugin, LightingPlugin.Plugin])))
        {
            await unitApp.StartAsync();
            var w = unitApp.World;
            w.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 5f, 0f })),
                LightingComponents.SpotLight.Init(("outerAngle", 1.35f), ("innerAngle", 1.2f), ("castShadows", 1u)));
            w.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 2f, 5f, 0f })),
                LightingComponents.SpotLight.Init(("outerAngle", 0.15f), ("innerAngle", 0.1f), ("castShadows", 1u)));
            w.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -2f, 5f, 0f })),
                LightingComponents.PointLight.Init(("castShadows", 1u)));
            unitApp.Step(1.0 / 60.0);

            var extracted = LightingComponents.ExtractFromWorld(w);
            // Dimensionless frustum span factor (world width per meter of depth); shader multiplies by local_shadows.info.w (1 / tilePx).
            var expectedWide = 2f * MathF.Tan(1.35f);
            var expectedNarrow = 2f * MathF.Tan(0.15f);
            const float expectedPoint = 2f;

            var f32 = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(extracted.Lights.AsSpan(16));
            var seenWide = 0f;
            var seenNarrow = 0f;
            var seenPoint = 0f;
            for (var i = 0; i < extracted.LightCount; i++)
            {
                var b = i * 16;
                var kind = (uint)MathF.Round(f32[b + 7]);
                var cosOuter = f32[b + 12];
                var texelScale = f32[b + 15];
                if (kind == LightingComponents.KindPoint) seenPoint = texelScale;
                else if (cosOuter < 0.5f) seenWide = texelScale;
                else seenNarrow = texelScale;
            }
            Assert.InRange(seenWide, expectedWide * 0.99f, expectedWide * 1.01f);
            Assert.InRange(seenNarrow, expectedNarrow * 0.99f, expectedNarrow * 1.01f);
            Assert.InRange(seenPoint, expectedPoint * 0.99f, expectedPoint * 1.01f);
            Assert.True(seenWide > seenNarrow * 25f);
        }

        // 2. Real GPU check: wide SpotLight (1.35 rad, shadowBias = 0) at shallow incidence on an unoccluded floor
        // should stay evenly lit without shadow acne, while a narrow SpotLight (0.15 rad) still casts a crisp shadow.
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

            var floorMesh = app.Assets.Create("icicle.mesh:ls_wide_floor", BakedMesh.FromMeshData(Primitives.CreateBox(24f, 0.2f, 24f)));
            var whiteMat = CreateMatteWhiteMaterial(app, "icicle.material:ls_wide_white");
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, -0.1f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", floorMesh), ("material", whiteMat)));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("zenithColor", new[] { 0f, 0f, 0f }),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("groundColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));

            var spotPos = new Vector3(0f, 1.0f, 4.0f);
            var spotEnt = app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { spotPos.X, spotPos.Y, spotPos.Z }),
                    ("rotation", LookAtRotationQuat(spotPos, new Vector3(0f, 0.5f, -6f)))),
                LightingComponents.SpotLight.Init(
                    ("color", new[] { 1f, 1f, 1f }),
                    ("intensity", 120f),
                    ("range", 25f),
                    ("innerAngle", 1.20f),
                    ("outerAngle", 1.35f),
                    ("castShadows", 1u),
                    ("shadowBias", 0.0f)));

            var camEye = new Vector3(0f, 2.5f, 3.0f);
            var camTarget = new Vector3(0f, 0f, -2.5f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { camEye.X, camEye.Y, camEye.Z }),
                    ("rotation", LookAtRotationQuat(camEye, camTarget))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "wide_spot_on.png" });
            var imgOn = host.Images["wide_spot_on.png"];

            app.World.Insert(spotEnt, LightingComponents.SpotLight.Init(
                ("color", new[] { 1f, 1f, 1f }),
                ("intensity", 120f),
                ("range", 25f),
                ("innerAngle", 1.20f),
                ("outerAngle", 1.35f),
                ("castShadows", 0u),
                ("shadowBias", 0.0f)));
            app.Step(1.0 / 60.0);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "wide_spot_off.png" });
            var imgOff = host.Images["wide_spot_off.png"];

            var meanOff = RegionMeanLuma(imgOff, 12, 24, 52, 52);
            var meanOn = RegionMeanLuma(imgOn, 12, 24, 52, 52);
            var maxDrop = 0.0;
            for (var y = 24; y <= 52; y++)
            {
                for (var x = 12; x <= 52; x++)
                {
                    var idx = (y * imgOn.Width + x) * 4;
                    var lOn = 0.2126 * imgOn.Pixels[idx] + 0.7152 * imgOn.Pixels[idx + 1] + 0.0722 * imgOn.Pixels[idx + 2];
                    var lOff = 0.2126 * imgOff.Pixels[idx] + 0.7152 * imgOff.Pixels[idx + 1] + 0.0722 * imgOff.Pixels[idx + 2];
                    if (lOff - lOn > maxDrop) maxDrop = lOff - lOn;
                }
            }
            Assert.True(meanOff > 40.0 && maxDrop < 5.0,
                $"Expected acne-free unoccluded wide SpotLight floor (meanOff={meanOff:F1}, meanOn={meanOn:F1}, maxDrop={maxDrop:F1}).");

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error: {err?.Message}");
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task LocalShadow_ToonShadingShiftTerminator_DoesNotLeakThroughOccluder()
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

            var wallMesh = app.Assets.Create("icicle.mesh:ls_toon_wall", BakedMesh.FromMeshData(Primitives.CreateBox(6f, 6f, 0.2f)));
            var blockerMesh = app.Assets.Create("icicle.mesh:ls_toon_blocker", BakedMesh.FromMeshData(Primitives.CreateBox(6f, 6f, 0.4f)));
            var toonMat = app.Assets.Create("icicle.material:ls_toon_mat", MaterialData.Create(
                BuiltInShadingModels.Toon,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 1.0, 1.0, 1.0),
                    ["shadeColorFactor"] = Vec(0.0, 0.0, 0.0),
                    ["shadingShiftFactor"] = JsonValue.Create(0.5),
                    ["shadingToonyFactor"] = JsonValue.Create(0.95),
                }));
            var blockerMat = CreateMatteWhiteMaterial(app, "icicle.material:ls_toon_blocker_mat");

            // Wall sits at z = 0 facing +Z (normal = +Z). SpotLight is slightly BEHIND the wall plane at z = -0.6, y = 3.0
            // so dot(n, dir) < 0 on the +Z front face, while dot(n, dir) + shadingShiftFactor (0.5) > 0!
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, -0.1f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", toonMat)));
            // Solid blocker between the SpotLight and the wall ensures the wall is 100% shadowed.
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 1.8f, -0.35f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", blockerMesh), ("material", blockerMat)));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("zenithColor", new[] { 0f, 0f, 0f }),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("groundColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));

            var spotPos = new Vector3(0f, 3.0f, -0.6f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { spotPos.X, spotPos.Y, spotPos.Z }),
                    ("rotation", LookAtRotationQuat(spotPos, Vector3.Zero))),
                LightingComponents.SpotLight.Init(
                    ("color", new[] { 1f, 1f, 1f }),
                    ("intensity", 120f),
                    ("range", 18f),
                    ("innerAngle", 0.9f),
                    ("outerAngle", 1.2f),
                    ("castShadows", 1u)));

            // Camera looks from +Z at the wall's +Z face (normal = +Z, dot(n, dir) ≈ -0.19 < 0).
            var camEye = new Vector3(0f, 0f, 3.0f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { camEye.X, camEye.Y, camEye.Z }),
                    ("rotation", LookAtRotationQuat(camEye, Vector3.Zero))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "toon_terminator.png" });
            var maxLuma = RegionMaxLuma(host.Images["toon_terminator.png"], 16, 16, 48, 48);
            Assert.True(maxLuma < 8.0,
                $"Expected occluded Toon surface with positive shadingShiftFactor to stay dark (shadowed), got max luma {maxLuma:F1}.");

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error: {err?.Message}");
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task SpotLightShadow_LowRes512ShadowMap_ScalesBiasWithActualAtlasResolutionWithoutAcne()
    {
        // Build light buffer via real ECS extraction (same pipeline as ThumbnailStudio / custom ShadowMapSize renderers).
        ExtractedLightingData extractedOn;
        ExtractedLightingData extractedOff;
        await using (var unitApp = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, VisibilityPlugin.Plugin, LightingPlugin.Plugin])))
        {
            await unitApp.StartAsync();
            var w = unitApp.World;
            w.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            w.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("zenithColor", new[] { 0f, 0f, 0f }),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("groundColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            var spotPos = new Vector3(0f, 1.0f, 4.0f);
            var spotEnt = w.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { spotPos.X, spotPos.Y, spotPos.Z }),
                    ("rotation", LookAtRotationQuat(spotPos, new Vector3(0f, 0.5f, -6f)))),
                LightingComponents.SpotLight.Init(
                    ("color", new[] { 1f, 1f, 1f }),
                    ("intensity", 120f),
                    ("range", 25f),
                    ("innerAngle", 1.20f),
                    ("outerAngle", 1.35f),
                    ("castShadows", 1u),
                    ("shadowBias", 0.0f)));
            unitApp.Step(1.0 / 60.0);
            extractedOn = LightingComponents.ExtractFromWorld(w);

            w.Insert(spotEnt, LightingComponents.SpotLight.Init(
                ("color", new[] { 1f, 1f, 1f }),
                ("intensity", 120f),
                ("range", 25f),
                ("innerAngle", 1.20f),
                ("outerAngle", 1.35f),
                ("castShadows", 0u),
                ("shadowBias", 0.0f)));
            unitApp.Step(1.0 / 60.0);
            extractedOff = LightingComponents.ExtractFromWorld(w);
        }

        // Unit check: GpuLight.spot_outer.w holds dimensionless frustum span (2 * tan(outerAngle)), not pre-divided by 2048.
        var packedF32 = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(extractedOn.Lights.AsSpan(16));
        var expectedSpan = 2f * MathF.Tan(1.35f);
        Assert.InRange(packedF32[15], expectedSpan * 0.99f, expectedSpan * 1.01f);

        // GPU check: ShadowMapSize = 512 (4x coarser texels than 2048) must stay acne-free with shadowBias = 0.
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1);
        using var textures = new TextureTable(pages.White);
        using var geometry = new GeometryPool(session);
        using var instances = new InstancePool(session);
        var frameInputs = new StaticFrameInputs
        {
            Lighting = extractedOn.Lighting,
            CastShadows = false,
            PostProcess = new PostProcessSettings { Tonemap = TonemapOperator.None, Exposure = 0f },
        };
        var views = new RenderViews();
        using var fp = new ForwardPlusRenderer(new Icicle.Render.OpaqueGeometry.OpaqueGeometryOptions
        {
            Session = session,
            Geometry = geometry,
            Instances = instances,
            Pages = pages,
            Textures = textures,
            Views = views,
            Frame = frameInputs,
            Models = [BuiltInShadingModels.Pbr],
            ShadowMapSize = 512,
        });
        var features = new List<IRenderFeature>(fp.Features) { Icicle.Render.Features.CompositeFeature.Create(session, frameInputs) };
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = features });
        var path = fp.Path with { Features = features.Select(static f => f.Id).ToArray() };

        var floorGm = geometry.Add(BakedMesh.FromMeshData(Primitives.CreateBox(24f, 0.2f, 24f)));
        var whiteMat = fp.Materials.Add(MaterialData.Create(
            BuiltInShadingModels.Pbr,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
            {
                ["baseColorFactor"] = Vec(0.9, 0.9, 0.9, 1.0),
                ["metallicFactor"] = JsonValue.Create(0.0),
                ["roughnessFactor"] = JsonValue.Create(0.95),
            }));
        var floorSlot = instances.Allocate(1UL, 1);
        var floorWorld = (float[])ViewMath.Identity3x4.Clone();
        floorWorld[7] = -0.1f;
        instances.Write(floorSlot, new InstanceRecord
        {
            World = floorWorld,
            Bounds = floorGm.Bounds,
            FirstCluster = (uint)floorGm.Sections[0].FirstCluster,
            ClusterCount = (uint)floorGm.Sections[0].ClusterCount,
            LeafClusterCount = (uint)floorGm.Sections[0].LeafClusterCount,
            Material = (uint)whiteMat,
            StaticVertexBase = (uint)floorGm.StaticVertexBase,
        });

        const int size = 64;
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "lowres_shadow_target",
            Size = new GpuExtent3D(size, size, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });

        var camEye = new Vector3(0f, 2.5f, 3.0f);
        var camTarget = new Vector3(0f, 0f, -2.5f);
        var q = LookAtRotationQuat(camEye, camTarget);
        var camMat = Matrix4x4.CreateFromQuaternion(new Quaternion(q[0], q[1], q[2], q[3]));
        float[] camTransform =
        [
            camMat.M11, camMat.M21, camMat.M31, camEye.X,
            camMat.M12, camMat.M22, camMat.M32, camEye.Y,
            camMat.M13, camMat.M23, camMat.M33, camEye.Z,
        ];
        var proj = CameraComponents.ProjectionMatrix(
            new ProjectionData { Kind = "perspective", FovY = MathF.PI / 3f, Near = 0.1f, Far = 50f },
            size,
            size);
        var cv = new CameraView
        {
            Id = "main",
            Camera = Entity.None,
            Path = path,
            Target = target,
            Viewport = (0, 0, size, size),
            Projection = proj,
            Transform = camTransform,
            ClearColor = [0f, 0f, 0f, 1f],
        };

        async Task<RgbaImage> RenderAsync(ExtractedLightingData data)
        {
            frameInputs.Lights = data.Lights;
            frameInputs.LocalShadowCasters = data.LocalShadowCasters;
            var rv = cv.ToRenderView(new GpuColor(0, 0, 0, 1));
            graph.Render([rv]);
            await session.Pipelines.ReadyAsync();
            graph.Render([rv]);
            var pixels = await session.ReadTextureAsync(target);
            return new RgbaImage(size, size, pixels);
        }

        session.Device.PushErrorScope(GpuErrorFilter.Validation);
        var imgOn = await RenderAsync(extractedOn);
        var imgOff = await RenderAsync(extractedOff);
        var err = await session.Device.PopErrorScopeAsync();
        Assert.True(err is null, $"WebGPU validation error: {err?.Message}");

        var meanOff = RegionMeanLuma(imgOff, 12, 24, 52, 52);
        var meanOn = RegionMeanLuma(imgOn, 12, 24, 52, 52);
        var maxDrop = 0.0;
        for (var y = 24; y <= 52; y++)
        {
            for (var x = 12; x <= 52; x++)
            {
                var idx = (y * imgOn.Width + x) * 4;
                var lOn = 0.2126 * imgOn.Pixels[idx] + 0.7152 * imgOn.Pixels[idx + 1] + 0.0722 * imgOn.Pixels[idx + 2];
                var lOff = 0.2126 * imgOff.Pixels[idx] + 0.7152 * imgOff.Pixels[idx + 1] + 0.0722 * imgOff.Pixels[idx + 2];
                if (lOff - lOn > maxDrop) maxDrop = lOff - lOn;
            }
        }
        Assert.True(meanOff > 40.0 && maxDrop < 5.0,
            $"Expected acne-free 512px local shadow atlas on unoccluded floor (meanOff={meanOff:F1}, meanOn={meanOn:F1}, maxDrop={maxDrop:F1}).");
    }
}
