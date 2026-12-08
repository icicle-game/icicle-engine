using System.Numerics;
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
public sealed class GtaoAndVolumetricParticlesGpuTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-gtao-vfx";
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

    private static (byte R, byte G, byte B, byte A) PixelAt(RgbaImage img, int x, int y)
    {
        var i = (y * img.Width + x) * 4;
        return (img.Pixels[i], img.Pixels[i + 1], img.Pixels[i + 2], img.Pixels[i + 3]);
    }

    private static double RegionMeanLuma(RgbaImage img, int x0, int y0, int x1, int y1)
    {
        var sum = 0.0;
        var count = 0;
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var p = PixelAt(img, x, y);
                sum += 0.2126 * p.R + 0.7152 * p.G + 0.0722 * p.B;
                count++;
            }
        }
        return sum / Math.Max(1, count);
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
    public async Task Gtao_DarkensConcaveCornerLeavesFlatFloorAndSkyIntact_EmitsZeroPassesWhenDisabled_OnBoth3dPaths()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 128, ["height"] = 128 });
            var floorMesh = app.Assets.Create("icicle.mesh:gtao_floor", BakedMesh.FromMeshData(Primitives.CreateBox(4f, 0.1f, 3f)));
            var wallMesh = app.Assets.Create("icicle.mesh:gtao_wall", BakedMesh.FromMeshData(Primitives.CreateBox(4f, 0.6f, 0.1f)));
            var matteWhite = app.Assets.Create("icicle.material:gtao_matte", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.75, 0.75, 0.75, 1.0),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                    ["roughnessFactor"] = JsonValue.Create(0.95),
                }));

            // Uniform unshadowed directional light + solid sky so corner & open floor have identical radiance without AO.
            var sunRot = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI * 0.42f);
            app.World.Spawn(
                CoreComponents.Transform.Init(("rotation", new[] { sunRot.X, sunRot.Y, sunRot.Z, sunRot.W })),
                LightingComponents.DirectionalLight.Init(("intensity", 0.9f), ("castShadows", 0u)));

            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("horizonColor", new[] { 0.12f, 0.42f, 0.88f }),
                ("zenithColor", new[] { 0.12f, 0.42f, 0.88f }),
                ("groundColor", new[] { 0.35f, 0.35f, 0.35f }),
                ("ambientIntensity", 0.9f)));

            // Floor top at y = 0, spanning z in [-3, 3]; back wall front at z = 0, rising y in [0, 1.2].
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, -0.1f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", floorMesh), ("material", matteWhite)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0.6f, -0.1f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", matteWhite)));

            var camRot = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -0.35f);
            var cam = app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { 0f, 1.2f, 3.2f }),
                    ("rotation", new[] { camRot.X, camRot.Y, camRot.Z, camRot.W })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var post = app.World.Spawn(LightingComponents.PostProcess.Init(
                ("tonemap", "pbrNeutral"),
                ("exposure", 0f),
                ("aoEnabled", 0u)));

            var session = Renderer.Of(app).Session;

            async Task VerifyPathAsync(string pathId, string tag)
            {
                app.World.Insert(cam, CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

                session.Device.PushErrorScope(GpuErrorFilter.Validation);
                try
                {
                    // 1. aoEnabled = 0: must emit 0 ssao passes.
                    app.World.Insert(post, LightingComponents.PostProcess.Init(
                        ("tonemap", "pbrNeutral"),
                        ("exposure", 0f),
                        ("aoEnabled", 0u)));
                    app.Step(1.0 / 60.0);
                    await CallRpcAsync(app, "render.ready");
                    app.Step(1.0 / 60.0);

                    var snapOff = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
                    var passesOff = snapOff!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
                    Assert.DoesNotContain(passesOff, id => id.Contains("ssao", StringComparison.Ordinal));
                    var resOff = snapOff["resources"]!.AsArray().Select(r => r!["name"]!.GetValue<string>()).ToArray();
                    Assert.DoesNotContain(resOff, r => r.EndsWith($"/{PublishedResources.SceneAo}", StringComparison.Ordinal));

                    await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"{tag}_off.png" });
                    var imgOff = host.Images[$"{tag}_off.png"];

                    // 2. aoEnabled = 1: must emit ssao passes, publish icicle.sceneAo, darken concave crease, keep open floor & sky intact.
                    app.World.Insert(post, LightingComponents.PostProcess.Init(
                        ("tonemap", "pbrNeutral"),
                        ("exposure", 0f),
                        ("aoEnabled", 1u),
                        ("aoRadius", 0.9f),
                        ("aoIntensity", 1.2f),
                        ("aoPower", 1.6f)));
                    app.Step(1.0 / 60.0);
                    await CallRpcAsync(app, "render.ready");
                    app.Step(1.0 / 60.0);

                    var snapOn = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
                    var passesOn = snapOn!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
                    Assert.Contains(passesOn, id => id.Contains("ssao_gtao", StringComparison.Ordinal));
                    Assert.Contains(passesOn, id => id.Contains("ssao_apply", StringComparison.Ordinal));
                    var resOn = snapOn["resources"]!.AsArray().Select(r => r!["name"]!.GetValue<string>()).ToArray();
                    Assert.Contains(resOn, r => r.EndsWith($"/{PublishedResources.SceneAo}", StringComparison.Ordinal));

                    await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"{tag}_on.png" });
                    var imgOn = host.Images[$"{tag}_on.png"];

                    // Sky pixels (top row, depth == 0) must be completely untouched.
                    var skyOff = PixelAt(imgOff, 64, 8);
                    var skyOn = PixelAt(imgOn, 64, 8);
                    Assert.True(skyOff.B > skyOff.R + 40, $"[{pathId}] Expected blue sky at (64,8), got {skyOff}");
                    Assert.InRange(Math.Abs(skyOff.R - skyOn.R), 0, 1);
                    Assert.InRange(Math.Abs(skyOff.G - skyOn.G), 0, 1);
                    Assert.InRange(Math.Abs(skyOff.B - skyOn.B), 0, 1);

                    // Concave 90-degree crease band (just below y=65 on the floor meeting the wall) must darken noticeably.
                    var cornerOff = RegionMeanLuma(imgOff, 54, 65, 74, 69);
                    var cornerOn = RegionMeanLuma(imgOn, 54, 65, 74, 69);
                    var openFloorOff = RegionMeanLuma(imgOff, 54, 108, 74, 114);
                    var openFloorOn = RegionMeanLuma(imgOn, 54, 108, 74, 114);

                    Assert.True(
                        cornerOff - cornerOn >= 18.0,
                        $"[{pathId}] Expected strong GTAO corner darkening (off={cornerOff:F1}, on={cornerOn:F1}, openOff={openFloorOff:F1}, openOn={openFloorOn:F1})");
                    Assert.True(
                        openFloorOn - cornerOn >= 15.0,
                        $"[{pathId}] Expected corner ({cornerOn:F1}) darker than open flat floor ({openFloorOn:F1})");
                    Assert.True(
                        Math.Abs(openFloorOff - openFloorOn) <= 6.0,
                        $"[{pathId}] Expected open flat floor nearly untouched by GTAO (off={openFloorOff:F1}, on={openFloorOn:F1})");

                    AssertNoFailedPipelines(app);
                }
                finally
                {
                    var err = await session.Device.PopErrorScopeAsync();
                    Assert.True(err is null, $"[{pathId}] WebGPU validation error: {err?.Message}");
                }
            }

            await VerifyPathAsync(ForwardPlusRenderer.PathId, "gtao_fp");
            await VerifyPathAsync(VisibilityBufferRenderer.PathId, "gtao_vb");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task Gtao_EmitsPassesOnlyForLitViewModesAndSkipsFullscreenDebugModes()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            var boxMesh = app.Assets.Create("icicle.mesh:gtao_vm_box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var matte = app.Assets.Create("icicle.material:gtao_vm_mat", MaterialData.Create(BuiltInShadingModels.Pbr));
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", matte)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("aoEnabled", 1u)));

            async Task<string[]> PassIdsForModeAsync(string mode)
            {
                await CallRpcAsync(app, "render.set_view_mode", new JsonObject { ["mode"] = mode });
                app.Step(1.0 / 60.0);
                await CallRpcAsync(app, "render.ready");
                var snap = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
                return snap!["passes"]!.AsArray().Select(p => p!["id"]!.GetValue<string>()).ToArray();
            }

            foreach (var litMode in new[] { "lit", "lighting", "litWireframe", "giProbes" })
            {
                var passes = await PassIdsForModeAsync(litMode);
                Assert.Contains(passes, id => id.Contains("ssao_gtao", StringComparison.Ordinal));
            }

            foreach (var debugMode in new[] { "depth", "normals", "instances", "clusters", "motionVectors", "reactiveMask", "unlit" })
            {
                var passes = await PassIdsForModeAsync(debugMode);
                Assert.DoesNotContain(passes, id => id.Contains("ssao", StringComparison.Ordinal));
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task TexturelessBillboardHasSoftRadialFalloffWhileMeshParticleStaysSolid()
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
            var boxMesh = app.Assets.Create("icicle.mesh:solid_particle_box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var billboardFx = app.Assets.Create("icicle.vfx:soft_billboard", VfxAsset.ParseToml("""
                format = "icicle.vfx@1"
                [[emitters]]
                name = "puff"
                capacity = 8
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
                size = [2.4, 2.4]
                rotation = [0.0, 0.0]
                angularVelocity = [0.0, 0.0]
                color = [1.0, 1.0, 1.0, 1.0]
                [emitters.render]
                mode = "billboard"
                blend = "alpha"
                lit = false
                sortMode = "none"
                """));
            var meshFx = app.Assets.Create("icicle.vfx:solid_mesh", VfxAsset.ParseToml("""
                format = "icicle.vfx@1"
                [[emitters]]
                name = "cube"
                capacity = 8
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
                size = [2.4, 2.4]
                rotation = [0.0, 0.0]
                angularVelocity = [0.0, 0.0]
                color = [1.0, 1.0, 1.0, 1.0]
                [emitters.render]
                mode = "mesh"
                mesh = "icicle.mesh:solid_particle_box"
                blend = "alpha"
                lit = false
                sortMode = "none"
                """));
            Assert.True(boxMesh != 0u);

            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));
            var ps = app.World.Spawn(
                CoreComponents.Transform.Init(),
                ParticlePlugin.ParticleSystem.Init(("effect", billboardFx), ("seed", 1u)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var rt = app.World.GetObjectResource<ParticleRuntime>(ParticleRuntime.Resource)!;
            rt.Renderer.WarmAllPipelines();
            await rt.ReadyAsync();

            app.Step(1.0 / 30.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 30.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "soft_bb.png" });
            var imgBb = host.Images["soft_bb.png"];

            var centerBb = PixelAt(imgBb, 32, 32);
            var midBb = PixelAt(imgBb, 32, 18);
            var cornerBb = PixelAt(imgBb, 12, 12);
            Assert.True(centerBb.R >= 230, $"Expected opaque untextured billboard center, got {centerBb}");
            Assert.True(midBb.R > 30 && midBb.R < centerBb.R - 20, $"Expected smooth radial mid falloff, got mid={midBb}, center={centerBb}");
            Assert.True(cornerBb.R <= 5, $"Expected untextured billboard corner inside quad to fade smoothly (not solid square), got {cornerBb}");

            // Switch to untextured mesh particle of the exact same world size: corner must remain solid.
            app.World.Insert(ps, ParticlePlugin.ParticleSystem.Init(("effect", meshFx), ("seed", 1u), ("time", 0f), ("resetNonce", 1u)));
            app.Step(1.0 / 30.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 30.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "solid_mesh.png" });
            var imgMesh = host.Images["solid_mesh.png"];

            var centerMesh = PixelAt(imgMesh, 32, 32);
            var cornerMesh = PixelAt(imgMesh, 14, 14);
            Assert.True(centerMesh.R >= 220, $"Expected solid untextured mesh particle center, got {centerMesh}");
            Assert.True(cornerMesh.R >= 180, $"Expected solid untextured mesh particle corner, got {cornerMesh}");
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task VolumetricSmoke_BacklitScatteringAndDensityMonotonicity_ZeroValidationErrorsOnBoth3dPaths()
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
            var backdropMesh = app.Assets.Create("icicle.mesh:vol_backdrop", BakedMesh.FromMeshData(Primitives.CreateBox(4f, 4f, 0.1f)));
            var darkMat = app.Assets.Create("icicle.material:vol_dark", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.02, 0.02, 0.02, 1.0),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                    ["roughnessFactor"] = JsonValue.Create(1.0),
                }));

            static string SmokeToml(bool volumetric, double density, double anisotropy, double selfShadow) => $$"""
                format = "icicle.vfx@1"
                [[emitters]]
                name = "smoke"
                capacity = 8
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
                size = [2.2, 2.2]
                rotation = [0.0, 0.0]
                angularVelocity = [0.0, 0.0]
                color = [0.65, 0.65, 0.65, 0.9]
                [emitters.render]
                mode = "billboard"
                blend = "alpha"
                softParticleFade = 0.25
                lit = true
                sortMode = "none"
                volumetric = {{(volumetric ? "true" : "false")}}
                density = {{density.ToString(System.Globalization.CultureInfo.InvariantCulture)}}
                anisotropy = {{anisotropy.ToString(System.Globalization.CultureInfo.InvariantCulture)}}
                selfShadow = {{selfShadow.ToString(System.Globalization.CultureInfo.InvariantCulture)}}
                """;

            var volHigh = app.Assets.Create("icicle.vfx:vol_high", VfxAsset.ParseToml(SmokeToml(true, 1.4, 0.65, 0.5)));
            var flatWrap = app.Assets.Create("icicle.vfx:flat_wrap", VfxAsset.ParseToml(SmokeToml(false, 1.4, 0.65, 0.5)));
            var volDense = app.Assets.Create("icicle.vfx:vol_dense", VfxAsset.ParseToml(SmokeToml(true, 2.2, 0.0, 0.0)));
            var volThin = app.Assets.Create("icicle.vfx:vol_thin", VfxAsset.ParseToml(SmokeToml(true, 0.25, 0.0, 0.0)));

            // Backdrop plane behind smoke so depth + shadow pipelines are active.
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, -2.5f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", backdropMesh), ("material", darkMat)));

            // Low dark ambient so directional sun scattering dominates.
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("horizonColor", new[] { 0.01f, 0.01f, 0.01f }),
                ("zenithColor", new[] { 0.01f, 0.01f, 0.01f }),
                ("groundColor", new[] { 0.01f, 0.01f, 0.01f }),
                ("ambientIntensity", 0.2f)));

            var qBacklit = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI);       // local +Z -> world -Z (sun behind smoke!)
            var qSideLit = Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.PI * 0.5f); // local +Z -> world +X (perpendicular)
            var sun = app.World.Spawn(
                CoreComponents.Transform.Init(("rotation", new[] { qBacklit.X, qBacklit.Y, qBacklit.Z, qBacklit.W })),
                LightingComponents.DirectionalLight.Init(("intensity", 1.2f), ("castShadows", 0u)));

            var ps = app.World.Spawn(
                CoreComponents.Transform.Init(),
                ParticlePlugin.ParticleSystem.Init(("effect", volHigh), ("seed", 5u)));

            var cam = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            // Use tonemap=none + aoEnabled=1 to stress GTAO + VisibilityBuffer + volumetric particles simultaneously.
            app.World.Spawn(LightingComponents.PostProcess.Init(
                ("tonemap", "none"),
                ("exposure", 0f),
                ("aoEnabled", 1u)));

            var rt = app.World.GetObjectResource<ParticleRuntime>(ParticleRuntime.Resource)!;
            await rt.ReadyAsync();

            var session = Renderer.Of(app).Session;

            async Task VerifyPathAsync(string pathId, string tag)
            {
                app.World.Insert(cam, CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

                session.Device.PushErrorScope(GpuErrorFilter.Validation);
                try
                {
                    // 1. Backlit volumetric smoke (high density)
                    app.World.Insert(sun, CoreComponents.Transform.Init(("rotation", new[] { qBacklit.X, qBacklit.Y, qBacklit.Z, qBacklit.W })));
                    app.World.Insert(ps, ParticlePlugin.ParticleSystem.Init(("effect", volHigh), ("seed", 5u), ("time", 0f), ("resetNonce", 10u)));
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.ready");
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"{tag}_backlit_hi.png" });
                    var imgBackHi = host.Images[$"{tag}_backlit_hi.png"];

                    // 2. Side-lit volumetric smoke (same density)
                    app.World.Insert(sun, CoreComponents.Transform.Init(("rotation", new[] { qSideLit.X, qSideLit.Y, qSideLit.Z, qSideLit.W })));
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.ready");
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"{tag}_sidelit_hi.png" });
                    var imgSideHi = host.Images[$"{tag}_sidelit_hi.png"];

                    // 2b. Backlit non-volumetric wrap-diffuse (flat) for direct forward-scatter comparison.
                    app.World.Insert(sun, CoreComponents.Transform.Init(("rotation", new[] { qBacklit.X, qBacklit.Y, qBacklit.Z, qBacklit.W })));
                    app.World.Insert(ps, ParticlePlugin.ParticleSystem.Init(("effect", flatWrap), ("seed", 5u), ("time", 0f), ("resetNonce", 13u)));
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.ready");
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"{tag}_backlit_flat.png" });
                    var imgBackFlat = host.Images[$"{tag}_backlit_flat.png"];

                    // 3. Beer-Lambert opacity monotonicity (selfShadow=0, isotropic, side-lit so no 255 saturation):
                    // higher density must increase alpha = 1 - exp(-thickness * density) over dark background.
                    app.World.Insert(sun, CoreComponents.Transform.Init(("rotation", new[] { qSideLit.X, qSideLit.Y, qSideLit.Z, qSideLit.W })));
                    app.World.Insert(ps, ParticlePlugin.ParticleSystem.Init(("effect", volDense), ("seed", 5u), ("time", 0f), ("resetNonce", 11u)));
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.ready");
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"{tag}_dense.png" });
                    var imgDense = host.Images[$"{tag}_dense.png"];

                    app.World.Insert(ps, ParticlePlugin.ParticleSystem.Init(("effect", volThin), ("seed", 5u), ("time", 0f), ("resetNonce", 12u)));
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.ready");
                    app.Step(1.0 / 30.0);
                    await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"{tag}_thin.png" });
                    var imgThin = host.Images[$"{tag}_thin.png"];

                    var backlitLuma = RegionMeanLuma(imgBackHi, 22, 22, 42, 42);
                    var sidelitLuma = RegionMeanLuma(imgSideHi, 22, 22, 42, 42);
                    var backlitFlatLuma = RegionMeanLuma(imgBackFlat, 22, 22, 42, 42);
                    var lowDensityLuma = RegionMeanLuma(imgThin, 26, 26, 38, 38);
                    var highDensityLuma = RegionMeanLuma(imgDense, 26, 26, 38, 38);

                    Assert.True(
                        backlitLuma > sidelitLuma + 25.0,
                        $"[{pathId}] Expected backlit volumetric smoke ({backlitLuma:F1}) brighter than side-lit ({sidelitLuma:F1})");
                    Assert.True(
                        backlitLuma > backlitFlatLuma + 25.0,
                        $"[{pathId}] Expected backlit volumetric smoke ({backlitLuma:F1}) brighter than flat wrap-diffuse ({backlitFlatLuma:F1})");
                    Assert.True(
                        highDensityLuma > lowDensityLuma + 10.0,
                        $"[{pathId}] Expected higher volumetric density ({highDensityLuma:F1}) to increase Beer-Lambert opacity over low density ({lowDensityLuma:F1})");

                    AssertNoFailedPipelines(app);
                }
                finally
                {
                    var err = await session.Device.PopErrorScopeAsync();
                    Assert.True(err is null, $"[{pathId}] WebGPU validation error: {err?.Message}");
                }
            }

            await VerifyPathAsync(ForwardPlusRenderer.PathId, "vol_fp");
            await VerifyPathAsync(VisibilityBufferRenderer.PathId, "vol_vb");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
