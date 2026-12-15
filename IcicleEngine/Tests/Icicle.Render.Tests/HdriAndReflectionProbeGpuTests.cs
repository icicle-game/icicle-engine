using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Particles;
using Icicle.Render.Pools;
using Icicle.Render.VisibilityBuffer;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class HdriAndReflectionProbeGpuTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-hdri-probes";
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

    private static (byte R, byte G, byte B) PixelAt(RgbaImage img, int x, int y)
    {
        var i = (y * img.Width + x) * 4;
        return (img.Pixels[i], img.Pixels[i + 1], img.Pixels[i + 2]);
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

    /// <summary>
    /// Builds a 6-color directional HDRI cubemap baked to BakedEnvMap:
    /// +X=Green, -X=Cyan, +Y=Blue, -Y=WarmBrown, +Z=Yellow, -Z=Red.
    /// </summary>
    private static BakedEnvMap BuildCompassEnvMap()
    {
        const int faceSize = 32;
        Vector3[] colors =
        [
            new(0.05f, 3.0f, 0.05f), // 0: +X green
            new(0.05f, 3.0f, 3.0f),  // 1: -X cyan
            new(0.10f, 0.30f, 3.0f), // 2: +Y blue
            new(0.45f, 0.20f, 0.05f),// 3: -Y warm brown
            new(3.0f, 3.0f, 0.05f),  // 4: +Z yellow
            new(3.0f, 0.05f, 0.05f), // 5: -Z red
        ];
        var faces = new float[6][];
        for (var f = 0; f < 6; f++)
        {
            var buf = new float[faceSize * faceSize * 3];
            for (var i = 0; i < faceSize * faceSize; i++)
            {
                buf[i * 3] = colors[f].X;
                buf[i * 3 + 1] = colors[f].Y;
                buf[i * 3 + 2] = colors[f].Z;
            }
            faces[f] = buf;
        }
        return EnvMapCache.BakeCubemapEnvMap(faces, faceSize);
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task SkyEnvironmentHdri_RendersHdriSkyboxAndReflections_RotatesZeroRebake_AndFallsBackWhenMissing(string pathId)
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 96, ["height"] = 64 });
            var sphereMesh = app.Assets.Create("icicle.mesh:hdri_sphere", BakedMesh.FromMeshData(Primitives.CreateSphere(0.7f, 24, 16)));
            var mirrorMat = app.Assets.Create("icicle.material:hdri_mirror", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 1.0, 1.0, 1.0),
                    ["metallicFactor"] = JsonValue.Create(1.0),
                    ["roughnessFactor"] = JsonValue.Create(0.05),
                }));
            var envAsset = BuildCompassEnvMap();
            var envHandle = app.Assets.Create("icicle.envMap:compass", envAsset);

            // Disable sun light so ONLY HDRI illuminates skybox and mirror sphere.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "reinhard"), ("exposure", 0f)));

            var skyEnt = app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "hdri"),
                ("envMap", envHandle),
                ("envRotation", 0f),
                ("ambientIntensity", 1f)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", sphereMesh), ("material", mirrorMat)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.2f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var renderer = Renderer.Of(app);
            var device = renderer.Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            // Verify SkyAmbient / GroundAmbient derived from HDRI.
            var extracted = app.World.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting)!;
            Assert.Equal(SkyMode.Hdri, extracted.Sky!.Mode);
            Assert.InRange(extracted.Lighting.Sky[2], envAsset.SkyAmbient.Z - 0.02f, envAsset.SkyAmbient.Z + 0.02f);
            Assert.InRange(extracted.Lighting.Ground[0], envAsset.GroundAmbient.X - 0.02f, envAsset.GroundAmbient.X + 0.02f);

            var cache = EnvMapCache.ForSession(renderer.Session, renderer.Pages, renderer.Textures);
            var bakesBeforeRot = cache.BakeCount;
            var uploadsBeforeRot = cache.UploadCount;
            Assert.Equal(0, bakesBeforeRot);
            Assert.Equal(1, uploadsBeforeRot);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"hdri_rot0_{pathId}.png" });
            var img0 = host.Images[$"hdri_rot0_{pathId}.png"];
            // Skybox pixel (left edge, horizon y=32) looks roughly -Z -> RED (R >> G, B).
            var bg0 = PixelAt(img0, 6, 32);
            Assert.True(bg0.R > 120 && bg0.R > bg0.G + 60 && bg0.R > bg0.B + 60,
                $"[{pathId}] Expected red -Z HDRI skybox at rot=0, got {bg0}");
            // Mirror sphere center (x=48, y=32) normal faces +Z, reflects +Z -> YELLOW (R,G >> B).
            var refl0 = PixelAt(img0, 48, 32);
            Assert.True(refl0.R > 120 && refl0.G > 120 && refl0.R > refl0.B + 60,
                $"[{pathId}] Expected yellow +Z reflection on mirror center at rot=0, got {refl0}");

            // Rotate HDRI by +90 deg: -Z maps to -X (CYAN: G,B >> R) and +Z maps to +X (GREEN: G >> R,B) with ZERO re-bake/re-upload!
            app.World.Insert(skyEnt, LightingComponents.SkyEnvironment.Init(
                ("mode", "hdri"),
                ("envMap", envHandle),
                ("envRotation", MathF.PI * 0.5f),
                ("ambientIntensity", 1f)));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"hdri_rot90_{pathId}.png" });
            var img90 = host.Images[$"hdri_rot90_{pathId}.png"];

            Assert.Equal(0, cache.BakeCount);
            Assert.Equal(uploadsBeforeRot, cache.UploadCount);

            var bg90 = PixelAt(img90, 6, 32);
            Assert.True(bg90.G > 120 && bg90.B > 120 && bg90.G > bg90.R + 60,
                $"[{pathId}] Expected cyan -X HDRI skybox at rot=pi/2, got {bg90}");
            var refl90 = PixelAt(img90, 48, 32);
            Assert.True(refl90.G > 120 && refl90.G > refl90.R + 60 && refl90.G > refl90.B + 60,
                $"[{pathId}] Expected green +X reflection on mirror center at rot=pi/2, got {refl90}");

            // Missing envMap (handle 0) in HDRI mode falls back gracefully with zero errors.
            app.World.Insert(skyEnt, LightingComponents.SkyEnvironment.Init(
                ("mode", "hdri"),
                ("envMap", 0u),
                ("zenithColor", new[] { 0.1f, 0.2f, 0.8f }),
                ("horizonColor", new[] { 0.5f, 0.6f, 0.8f }),
                ("ambientIntensity", 1f)));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"hdri_missing_{pathId}.png" });

            AssertNoFailedPipelines(app);
            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"[{pathId}] WebGPU validation error: {err?.Message}");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static BakedEnvMap BuildSolidEnvMap(Vector3 color)
    {
        const int faceSize = 16;
        var faces = new float[6][];
        for (var f = 0; f < 6; f++)
        {
            var buf = new float[faceSize * faceSize * 3];
            for (var i = 0; i < faceSize * faceSize; i++)
            {
                buf[i * 3] = color.X;
                buf[i * 3 + 1] = color.Y;
                buf[i * 3 + 2] = color.Z;
            }
            faces[f] = buf;
        }
        return EnvMapCache.BakeCubemapEnvMap(faces, faceSize);
    }

    private static BakedEnvMap BuildParallaxEnvMap()
    {
        // +Z face: left half (world +X? Remember +Z face ndcX=-d.X/d.Z, so d.X > 0 is LEFT of face!) is RED, right half (d.X < 0) is BLUE.
        // Paint directly by world direction via cubemap: world +X hemisphere = bright RED, world -X hemisphere = bright BLUE.
        const int w = 64, h = 32;
        var rgb = new float[w * h * 3];
        for (var y = 0; y < h; y++)
        {
            var theta = ((y + 0.5f) / h) * MathF.PI;
            var sinT = MathF.Sin(theta);
            var cosT = MathF.Cos(theta);
            for (var x = 0; x < w; x++)
            {
                var phi = (((x + 0.5f) / w) - 0.5f) * 2f * MathF.PI;
                var dir = new Vector3(sinT * MathF.Sin(phi), cosT, -sinT * MathF.Cos(phi));
                var col = dir.X >= 0.25f ? new Vector3(4f, 0.05f, 0.05f) : new Vector3(0.05f, 0.05f, 4f);
                var i = (y * w + x) * 3;
                rgb[i] = col.X;
                rgb[i + 1] = col.Y;
                rgb[i + 2] = col.Z;
            }
        }
        return EnvMapCache.BakeEquirectangularEnvMap(rgb, w, h);
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task ReflectionProbe_OverridesSpecular_BlendsOutsideObb_RespectsPriorityAndBoxProjection(string pathId)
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
            var sphereMesh = app.Assets.Create("icicle.mesh:rp_sphere", BakedMesh.FromMeshData(Primitives.CreateSphere(0.55f, 24, 16)));
            var mirrorMat = app.Assets.Create("icicle.material:rp_mirror", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 1.0, 1.0, 1.0),
                    ["metallicFactor"] = JsonValue.Create(1.0),
                    ["roughnessFactor"] = JsonValue.Create(0.05),
                }));

            var redEnv = app.Assets.Create("icicle.envMap:rp_red", BuildSolidEnvMap(new Vector3(4f, 0.05f, 0.05f)));
            var greenEnv = app.Assets.Create("icicle.envMap:rp_green", BuildSolidEnvMap(new Vector3(0.05f, 4f, 0.05f)));
            var parallaxEnv = app.Assets.Create("icicle.envMap:rp_parallax", BuildParallaxEnvMap());

            // Global solid BLUE sky, zero sun.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("horizonColor", new[] { 0.05f, 0.1f, 3.0f }),
                ("ambientIntensity", 1f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "reinhard"), ("exposure", 0f)));

            // 3 spheres: Left (-2,0,0), Center (0,0,0), Right (+2,0,0).
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -2.0f, 0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", sphereMesh), ("material", mirrorMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0.0f, 0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", sphereMesh), ("material", mirrorMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 2.0f, 0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", sphereMesh), ("material", mirrorMat)));

            // Probe A (RED, priority 0) covers Left + Center: centered at (-1,0,0), halfExtents (1.8, 2, 2).
            var probeA = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -1.0f, 0f, 0f })),
                LightingComponents.ReflectionProbe.Init(
                    ("envMap", redEnv),
                    ("halfExtents", new[] { 1.8f, 2f, 2f }),
                    ("blendDistance", 0.2f),
                    ("boxProjection", 0u),
                    ("priority", 0)));

            // Probe B (GREEN, priority 10) covers ONLY Center: centered at (0,0,0), halfExtents (0.8, 2, 2).
            var probeB = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0.0f, 0f, 0f })),
                LightingComponents.ReflectionProbe.Init(
                    ("envMap", greenEnv),
                    ("halfExtents", new[] { 0.8f, 2f, 2f }),
                    ("blendDistance", 0.1f),
                    ("boxProjection", 0u),
                    ("priority", 10)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 4.5f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"rp_prio_{pathId}.png" });
            var img = host.Images[$"rp_prio_{pathId}.png"];

            // Projection: fovY=60deg, aspect=2, z=4.5 -> x=±2 maps to ndcX=±2/(4.5*tan30*2)=±0.385 -> px≈39, 64, 89.
            var leftPx = PixelAt(img, 39, 32);
            var centerPx = PixelAt(img, 64, 32);
            var rightPx = PixelAt(img, 89, 32);

            Assert.True(leftPx.R > 120 && leftPx.R > leftPx.G + 60 && leftPx.R > leftPx.B + 60,
                $"[{pathId}] Left sphere inside Probe A should reflect RED, got {leftPx}");
            Assert.True(centerPx.G > 120 && centerPx.G > centerPx.R + 60 && centerPx.G > centerPx.B + 60,
                $"[{pathId}] Center sphere inside overlapping high-priority Probe B should reflect GREEN, got {centerPx}");
            Assert.True(rightPx.B > 120 && rightPx.B > rightPx.R + 60 && rightPx.B > rightPx.G + 60,
                $"[{pathId}] Right sphere outside probes should reflect global BLUE sky, got {rightPx}");

            // Box Projection test: place single probe centered at (-1.5, 0, 0), halfExtents (4, 3, 2) with parallaxEnv.
            // Center sphere at (0, 0, 0) has localPos = (+1.5, 0, 0), front normal faces +Z (reflects +Z).
            // With boxProjection=0: ray +Z samples (0, 0, 1) -> dir.X=0 < 0.25 -> BLUE.
            // With boxProjection=1: ray exits +Z wall at localHit=(1.5, 0, 2) -> dir=normalize(1.5, 0, 2) -> dir.X=0.6 > 0.25 -> RED!
            app.World.Despawn(probeA);
            app.World.Despawn(probeB);
            var bpProbe = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -1.5f, 0f, 0f })),
                LightingComponents.ReflectionProbe.Init(
                    ("envMap", parallaxEnv),
                    ("halfExtents", new[] { 4f, 3f, 2f }),
                    ("blendDistance", 0.2f),
                    ("boxProjection", 0u),
                    ("priority", 5)));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"rp_bp_off_{pathId}.png" });
            var bpOff = PixelAt(host.Images[$"rp_bp_off_{pathId}.png"], 64, 32);
            Assert.True(bpOff.B > bpOff.R + 60,
                $"[{pathId}] With boxProjection=0 expected BLUE reflection along +Z, got {bpOff}");

            app.World.Insert(bpProbe, LightingComponents.ReflectionProbe.Init(
                ("envMap", parallaxEnv),
                ("halfExtents", new[] { 4f, 3f, 2f }),
                ("blendDistance", 0.2f),
                ("boxProjection", 1u),
                ("priority", 5)));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"rp_bp_on_{pathId}.png" });
            var bpOn = PixelAt(host.Images[$"rp_bp_on_{pathId}.png"], 64, 32);
            Assert.True(bpOn.R > bpOn.B + 60,
                $"[{pathId}] With boxProjection=1 expected parallax-shifted RED reflection, got {bpOn}");

            AssertNoFailedPipelines(app);
            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"[{pathId}] WebGPU validation error: {err?.Message}");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task ReflectionProbe_RespectsWebGpuBindingCeiling_WithDdgiOnAndOff_Translucent_LocalShadows_AndLitParticles(string pathId)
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
            var sphereMesh = app.Assets.Create("icicle.mesh:ceil_sphere", BakedMesh.FromMeshData(Primitives.CreateSphere(0.75f, 20, 14)));
            var paneMesh = app.Assets.Create("icicle.mesh:ceil_pane", BakedMesh.FromMeshData(Primitives.CreateBox(0.8f, 0.8f, 0.05f)));

            var mirrorMat = app.Assets.Create("icicle.material:ceil_mirror", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 1.0, 1.0, 1.0),
                    ["metallicFactor"] = JsonValue.Create(1.0),
                    ["roughnessFactor"] = JsonValue.Create(0.05),
                }));
            var glassMat = app.Assets.Create("icicle.material:ceil_glass", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.9, 0.95, 1.0, 0.35),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                    ["roughnessFactor"] = JsonValue.Create(0.1),
                },
                renderState: new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));
            var greenEnv = app.Assets.Create("icicle.envMap:ceil_green", BuildSolidEnvMap(new Vector3(0.05f, 4f, 0.05f)));

            // Mirror sphere + 3D AlphaMode.Blend translucent pane + Local Shadow PointLight & SpotLight + lit Particles + ReflectionProbe!
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", sphereMesh), ("material", mirrorMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -1.2f, 0f, 0.8f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", paneMesh), ("material", glassMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 2.5f, 2.5f, 2.5f })),
                LightingComponents.PointLight.Init(("intensity", 6f), ("range", 12f), ("castShadows", 1u)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -2.5f, 2.5f, 2.5f })),
                LightingComponents.SpotLight.Init(("intensity", 6f), ("range", 12f), ("castShadows", 1u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("horizonColor", new[] { 0.05f, 0.05f, 0.3f }),
                ("ambientIntensity", 1f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "reinhard"), ("exposure", 0f)));
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.ReflectionProbe.Init(("envMap", greenEnv), ("halfExtents", new[] { 5f, 5f, 5f })));

            var fx = app.Assets.Create("icicle.vfx:ceil_fx", VfxAsset.ParseToml("""
                format = "icicle.vfx@1"
                [[emitters]]
                name = "lit_sparks"
                capacity = 32
                looping = true
                [emitters.spawn]
                rate = 40.0
                [emitters.init]
                lifetime = [4.0, 4.0]
                size = [0.08, 0.08]
                [emitters.render]
                mode = "billboard"
                lighting = "lit"
                sortMode = "none"
                """));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 1.4f, 1.0f, 0.5f })),
                ParticlePlugin.ParticleSystem.Init(("effect", fx), ("seed", 7u)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.2f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var rt = app.World.GetObjectResource<ParticleRuntime>(ParticleRuntime.Resource)!;
            await rt.ReadyAsync();

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            // 1. DDGI OFF: probe still binds cleanly at @group(3) @binding(8) and reflects GREEN.
            app.World.InsertResource(GiResources.GlobalIllumination, ("enabled", 0u));
            for (var i = 0; i < 2; i++) { app.Step(1.0 / 30.0); await CallRpcAsync(app, "render.ready"); }
            app.Step(1.0 / 30.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"ceil_ddgi_off_{pathId}.png" });
            var offPx = PixelAt(host.Images[$"ceil_ddgi_off_{pathId}.png"], 32, 32);
            Assert.True(offPx.G > 120 && offPx.G > offPx.R + 50,
                $"[{pathId}] DDGI OFF: expected green probe reflection on center mirror, got {offPx}");

            // 2. DDGI ON: full binding ceiling (4 groups, 8 storage, 16 textures, 6 UBOs) -> 0 validation errors, still reflects GREEN!
            app.World.InsertResource(GiResources.GlobalIllumination, ("enabled", 1u), ("preset", "low"));
            for (var i = 0; i < 3; i++) { app.Step(1.0 / 30.0); await CallRpcAsync(app, "render.ready"); }
            app.Step(1.0 / 30.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = $"ceil_ddgi_on_{pathId}.png" });
            var onPx = PixelAt(host.Images[$"ceil_ddgi_on_{pathId}.png"], 32, 32);
            Assert.True(onPx.G > 120 && onPx.G > onPx.R + 50,
                $"[{pathId}] DDGI ON: expected green probe reflection on center mirror, got {onPx}");

            AssertNoFailedPipelines(app);
            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"[{pathId}] WebGPU validation error at binding ceiling: {err?.Message}");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private sealed class LoseableDevice(IGpuDevice inner) : IGpuDevice, IGpuUnwrappable
    {
        private readonly TaskCompletionSource<GpuDeviceLostInfo> _lost = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _createdViews;
        private int _disposedViews;
        private int _createdLayouts;
        private int _disposedLayouts;
        private int _createdPipeLayouts;
        private int _disposedPipeLayouts;
        private int _createdSamplers;
        private int _disposedSamplers;
        public int CreatedViews => Volatile.Read(ref _createdViews);
        public int ActiveViews => Volatile.Read(ref _createdViews) - Volatile.Read(ref _disposedViews);
        public int ActiveLayouts => Volatile.Read(ref _createdLayouts) - Volatile.Read(ref _disposedLayouts);
        public int ActivePipelineLayouts => Volatile.Read(ref _createdPipeLayouts) - Volatile.Read(ref _disposedPipeLayouts);
        public int ActiveSamplers => Volatile.Read(ref _createdSamplers) - Volatile.Read(ref _disposedSamplers);
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, int> _activeByLabel = new(StringComparer.Ordinal);
        /// <summary>Live samplers, bind group layouts and pipeline layouts created with <paramref name="label"/>.</summary>
        public int ActiveLabeled(string label) => _activeByLabel.GetValueOrDefault(label);
        private void Labeled(string label, int delta) => _activeByLabel.AddOrUpdate(label, delta, (_, n) => n + delta);
        public void TriggerLost() => _lost.TrySetResult(new GpuDeviceLostInfo(GpuDeviceLostReason.Unknown, "Simulated device loss"));
        public object Inner => inner;
        public string Label { get => inner.Label; set => inner.Label = value; }
        public IReadOnlySet<string> Features => inner.Features;
        public GpuLimits Limits => inner.Limits;
        public GpuAdapterInfo AdapterInfo => inner.AdapterInfo;
        public IGpuQueue Queue => inner.Queue;
        public Task<GpuDeviceLostInfo> Lost => _lost.Task;
        public event Action<GpuError>? UncapturedError { add => inner.UncapturedError += value; remove => inner.UncapturedError -= value; }
        public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor) => inner.CreateBuffer(descriptor);
        public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => new TrackedViewTexture(inner.CreateTexture(descriptor), this);
        public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null)
        {
            Interlocked.Increment(ref _createdSamplers);
            Labeled(descriptor?.Label ?? "", 1);
            return new TrackedSampler(inner.CreateSampler(descriptor), descriptor?.Label ?? "", this);
        }
        public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor)
        {
            Interlocked.Increment(ref _createdLayouts);
            Labeled(descriptor.Label ?? "", 1);
            return new TrackedBindGroupLayout(inner.CreateBindGroupLayout(descriptor), descriptor.Label ?? "", this);
        }
        public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor)
        {
            Interlocked.Increment(ref _createdPipeLayouts);
            Labeled(descriptor.Label ?? "", 1);
            return new TrackedPipelineLayout(inner.CreatePipelineLayout(descriptor), descriptor.Label ?? "", this);
        }
        public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) => inner.CreateBindGroup(descriptor);
        public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => inner.CreateShaderModule(descriptor);
        public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipeline(descriptor);
        public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipelineAsync(descriptor);
        public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipeline(descriptor);
        public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipelineAsync(descriptor);
        public Action? OnCreateCommandEncoder { get; set; }
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null)
        {
            OnCreateCommandEncoder?.Invoke();
            return inner.CreateCommandEncoder(descriptor);
        }
        public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => inner.CreateRenderBundleEncoder(descriptor);
        public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => inner.CreateQuerySet(descriptor);
        public void PushErrorScope(GpuErrorFilter filter) => inner.PushErrorScope(filter);
        public Task<GpuError?> PopErrorScopeAsync() => inner.PopErrorScopeAsync();
        public void Destroy() => inner.Destroy();
        public void Dispose() { }

        private sealed class TrackedViewTexture(IGpuTexture innerTex, LoseableDevice owner) : IGpuTexture, IGpuUnwrappable
        {
            public object Inner => innerTex;
            public string Label { get => innerTex.Label; set => innerTex.Label = value; }
            public uint Width => innerTex.Width;
            public uint Height => innerTex.Height;
            public uint DepthOrArrayLayers => innerTex.DepthOrArrayLayers;
            public uint MipLevelCount => innerTex.MipLevelCount;
            public uint SampleCount => innerTex.SampleCount;
            public GpuTextureDimension Dimension => innerTex.Dimension;
            public GpuTextureFormat Format => innerTex.Format;
            public GpuTextureUsage Usage => innerTex.Usage;
            public IGpuTextureView CreateView(GpuTextureViewDescriptor? descriptor = null)
            {
                Interlocked.Increment(ref owner._createdViews);
                return new TrackedView(innerTex.CreateView(descriptor), owner);
            }
            public void Destroy() => innerTex.Destroy();
            public void Dispose() => innerTex.Dispose();
        }

        private sealed class TrackedView(IGpuTextureView innerView, LoseableDevice owner) : IGpuTextureView, IGpuUnwrappable
        {
            private int _disposed;
            public object Inner => innerView;
            public string Label { get => innerView.Label; set => innerView.Label = value; }
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                    Interlocked.Increment(ref owner._disposedViews);
                innerView.Dispose();
            }
        }

        private sealed class TrackedSampler(IGpuSampler innerSampler, string createdLabel, LoseableDevice owner) : IGpuSampler, IGpuUnwrappable
        {
            private int _disposed;
            public object Inner => innerSampler;
            public string Label { get => innerSampler.Label; set => innerSampler.Label = value; }
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Increment(ref owner._disposedSamplers);
                    owner.Labeled(createdLabel, -1);
                }
                innerSampler.Dispose();
            }
        }

        private sealed class TrackedBindGroupLayout(IGpuBindGroupLayout innerLayout, string createdLabel, LoseableDevice owner) : IGpuBindGroupLayout, IGpuUnwrappable
        {
            private int _disposed;
            public object Inner => innerLayout;
            public string Label { get => innerLayout.Label; set => innerLayout.Label = value; }
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Increment(ref owner._disposedLayouts);
                    owner.Labeled(createdLabel, -1);
                }
                innerLayout.Dispose();
            }
        }

        private sealed class TrackedPipelineLayout(IGpuPipelineLayout innerLayout, string createdLabel, LoseableDevice owner) : IGpuPipelineLayout, IGpuUnwrappable
        {
            private int _disposed;
            public object Inner => innerLayout;
            public string Label { get => innerLayout.Label; set => innerLayout.Label = value; }
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) == 0)
                {
                    Interlocked.Increment(ref owner._disposedPipeLayouts);
                    owner.Labeled(createdLabel, -1);
                }
                innerLayout.Dispose();
            }
        }
    }

    private sealed class LoseableGpuHost(IGpu gpu) : IRenderHost, IDisposable
    {
        private readonly List<GpuSession> _ownedSessions = [];
        public LoseableDevice? CurrentDevice { get; private set; }
        public string Name => "test-gpu-loseable";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu? Gpu => null;
        public string GpuBackend => "vulkan-llvmpipe";
        public Dictionary<string, RgbaImage> Images { get; } = new(StringComparer.Ordinal);
        public Func<Task<IGpuDevice>> SharedDeviceFactory => async () =>
        {
            var session = await GpuSession.CreateAsync(gpu);
            _ownedSessions.Add(session);
            CurrentDevice = new LoseableDevice(session.Device);
            return CurrentDevice;
        };
        public Func<string, RgbaImage, Task> WriteImageAsync => (path, image) =>
        {
            Images[path] = image;
            return Task.CompletedTask;
        };
        public void Dispose()
        {
            foreach (var s in _ownedSessions) s.Dispose();
            _ownedSessions.Clear();
        }
    }

    [Fact]
    public async Task ReflectionProbeBaker_CapturesSceneWall_SurvivesDeviceLoss_AndClearsCleanly()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });
            var sphereMesh = app.Assets.Create("icicle.mesh:bake_sphere", BakedMesh.FromMeshData(Primitives.CreateSphere(0.75f, 24, 16)));
            var wallMesh = app.Assets.Create("icicle.mesh:bake_wall", BakedMesh.FromMeshData(Primitives.CreateBox(16f, 16f, 0.2f)));

            var mirrorMat = app.Assets.Create("icicle.material:bake_mirror", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 1.0, 1.0, 1.0),
                    ["metallicFactor"] = JsonValue.Create(1.0),
                    ["roughnessFactor"] = JsonValue.Create(0.05),
                }));
            var magentaWallMat = app.Assets.Create("icicle.material:bake_magenta_wall", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.0, 0.0, 0.0, 1.0),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                    ["roughnessFactor"] = JsonValue.Create(1.0),
                    ["emissiveFactor"] = Vec(5.0, 0.1, 5.0),
                }));

            // Mirror sphere at origin; bright emissive MAGENTA wall behind camera at z=+5 (mirror reflects +Z!).
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", sphereMesh), ("material", mirrorMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5.0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", wallMesh), ("material", magentaWallMat)));

            // Dark sky & zero sun -> unbaked mirror reflects black!
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "reinhard"), ("exposure", 0f)));

            // Local ReflectionProbe centered at origin with no asset envMap (scene-baked).
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                LightingComponents.ReflectionProbe.Init(
                    ("halfExtents", new[] { 4f, 4f, 4f }),
                    ("blendDistance", 0.5f),
                    ("boxProjection", 0u),
                    ("captureOffset", new[] { 0f, 0f, 1.2f })));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            // 1. Before baking: mirror sphere is dark.
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "bake_before.png" });
            var beforePx = PixelAt(host.Images["bake_before.png"], 32, 32);
            Assert.True(beforePx.R < 20 && beforePx.G < 20 && beforePx.B < 20, $"Expected dark unbaked mirror, got {beforePx}");

            // 2. Bake reflection probes via RPC -> mirror sphere reflects the MAGENTA wall!
            var bakeRes = (JsonObject?)await CallRpcAsync(app, "render.bake_reflection_probes", new JsonObject { ["faceSize"] = 64 });
            Assert.NotNull(bakeRes);
            Assert.Equal(1, bakeRes["bakedCount"]!.GetValue<int>());

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "bake_after.png" });
            var afterPx = PixelAt(host.Images["bake_after.png"], 32, 32);
            Assert.True(afterPx.R > 120 && afterPx.B > 120 && afterPx.R > afterPx.G + 60,
                $"Expected bright MAGENTA wall reflection after bake, got {afterPx}");

            // 3. Simulate GPU device loss & session rebuild -> baked probe must restore cleanly on generation 2 with zero double-free!
            var gen1 = Renderer.Of(app).Session.Generation;
            host.CurrentDevice!.TriggerLost();
            for (var attempt = 0; attempt < 30; attempt++)
            {
                app.Step(1.0 / 60.0);
                var r = Renderer.Of(app);
                if (r.Session.Generation > gen1 && !r.Rebuilding) break;
                await Task.Delay(25);
            }
            var rebuilt = Renderer.Of(app);
            Assert.True(rebuilt.Session.Generation > gen1 && !rebuilt.Rebuilding, "Expected GPU session to rebuild cleanly after device loss");
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "bake_after_loss.png" });
            var lossPx = PixelAt(host.Images["bake_after_loss.png"], 32, 32);
            Assert.True(lossPx.R > 120 && lossPx.B > 120 && lossPx.R > lossPx.G + 60,
                $"Expected baked MAGENTA probe reflection to survive device loss, got {lossPx}");

            // 4. Clear reflection probes via RPC -> mirror returns to dark and linear 256 page layer count stays non-negative (no double-free).
            var clearRes = (JsonObject?)await CallRpcAsync(app, "render.clear_reflection_probes");
            Assert.NotNull(clearRes);
            Assert.True(clearRes["cleared"]!.GetValue<bool>());
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "bake_cleared.png" });
            var clearedPx = PixelAt(host.Images["bake_cleared.png"], 32, 32);
            Assert.True(clearedPx.R < 20 && clearedPx.G < 20 && clearedPx.B < 20,
                $"Expected dark mirror after clear_reflection_probes, got {clearedPx}");

            var used256 = rebuilt.Pages.Stats().Single(s => s.Key == "wrap/rgba8unorm/256").Layers.Used;
            Assert.True(used256 >= 0, $"wrap/rgba8unorm/256 used layer count must never go negative (double-free), got {used256}");
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task SkyFeatureHdri_DisposesTransientDepthTextureViewEveryFrame()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            var renderer = Renderer.Of(app);
            var env = BuildCompassEnvMap();
            var frameInputs = new StaticFrameInputs
            {
                Lighting = Lighting.Default,
                Sky = new SkySettings
                {
                    Mode = SkyMode.Hdri,
                    EnvMap = 1u,
                    ResolvedEnvMap = env,
                    AmbientIntensity = 1f,
                },
            };

            var producer = new DelegateViewFeature(
                "test.skyProducer",
                before: [Icicle.Render.Features.SkyFeature.FeatureId],
                publishes: [PublishedResources.SceneColor, PublishedResources.SceneDepth],
                setup: static (g, v) =>
                {
                    var depth = g.CreateTexture(PublishedResources.SceneDepth, new GraphTextureDescriptor
                    {
                        Format = GpuTextureFormat.Depth32Float,
                        ClearDepth = 0f,
                    });
                    g.RasterPass("clear_depth", new RasterPassDeclaration { Depth = depth }, static (_, _) => { });
                    g.Publish(PublishedResources.SceneColor, v.Target);
                    g.Publish(PublishedResources.SceneDepth, depth);
                });

            var skyFeature = Icicle.Render.Features.SkyFeature.Create(renderer.Session, frameInputs, () => renderer);
            using var graph = new RenderGraph(renderer.Session, new RenderGraphOptions
            {
                Features = [producer, skyFeature],
            });
            using var target = renderer.Session.CreateTexture(new GpuTextureDescriptor
            {
                Label = "sky.hdri.target",
                Size = new GpuExtent3D(32, 32, 1),
                Format = GpuTextureFormat.Rgba16Float,
                Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
            });

            var path = new RenderPath("test.hdriSky", ["test.skyProducer", Icicle.Render.Features.SkyFeature.FeatureId]);
            var proj = CameraComponents.ProjectionMatrix(
                new ProjectionData { Kind = "perspective", FovY = MathF.PI / 3f, Near = 0.1f, Far = 50f },
                32,
                32);
            var cameraView = new CameraView
            {
                Id = "main",
                Camera = Entity.None,
                Path = path,
                Target = target,
                Viewport = (0, 0, 32, 32),
                Projection = proj,
                Transform = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 3],
                ClearColor = [0, 0, 0, 1],
            };
            var view = cameraView.ToRenderView(new GpuColor(0, 0, 0, 1));

            // Warm up async pipeline compilation, then wait for pipeline readiness.
            graph.Render([view]);
            await CallRpcAsync(app, "render.ready");
            graph.Render([view]);

            var dev = host.CurrentDevice!;
            var createdBefore = dev.CreatedViews;
            var activeBefore = dev.ActiveViews;

            for (var i = 0; i < 4; i++)
                graph.Render([view]);

            Assert.True(dev.CreatedViews >= createdBefore + 4, "Expected HDRI sky pass to create a depth view each frame.");
            Assert.Equal(activeBefore, dev.ActiveViews);
            AssertNoFailedPipelines(app);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReflectionProbeBaker_PreservesSnapshot_DoesNotSetGlobalSuppress_RejectsAssetProbe_AndPrunesDeadEntities()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 48, ["height"] = 48 });
            var boxMesh = app.Assets.Create("icicle.mesh:rp_hard_box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var mat = app.Assets.Create("icicle.material:rp_hard_mat", MaterialData.Create(BuiltInShadingModels.Pbr));
            var greenEnv = app.Assets.Create("icicle.envMap:rp_hard_green", BuildSolidEnvMap(new Vector3(0.05f, 2.5f, 0.05f)));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", mat)));

            var sceneProbe = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                LightingComponents.ReflectionProbe.Init(("halfExtents", new[] { 4f, 4f, 4f })));
            var assetProbe = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 10f, 0f, 0f })),
                LightingComponents.ReflectionProbe.Init(("envMap", greenEnv), ("halfExtents", new[] { 4f, 4f, 4f })));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            // 1. Explicitly targeting a probe that already has an envMap asset fails closed with InvalidParams.
            var err = await Assert.ThrowsAsync<IcicleError>(() =>
                CallRpcAsync(app, "render.bake_reflection_probes", new JsonObject { ["entity"] = (long)assetProbe.Raw, ["faceSize"] = 32 }));
            Assert.Equal(IcicleErrorCodes.InvalidParams, err.Code);

            // 2. Capture main snapshot before baking; observe store.SuppressProbes during bake.
            var snapBefore = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
            Assert.NotNull(snapBefore);
            var viewsBefore = snapBefore["views"]!.ToJsonString();
            var passesBefore = snapBefore["passes"]!.ToJsonString();

            var store = app.World.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource)!;
            var sawGlobalSuppress = false;
            host.CurrentDevice!.OnCreateCommandEncoder = () =>
            {
                if (store.SuppressProbes) sawGlobalSuppress = true;
            };
            try
            {
                var res = (JsonObject?)await CallRpcAsync(app, "render.bake_reflection_probes", new JsonObject { ["faceSize"] = 32 });
                Assert.NotNull(res);
                Assert.Equal(1, res["bakedCount"]!.GetValue<int>());
            }
            finally
            {
                host.CurrentDevice!.OnCreateCommandEncoder = null;
            }
            Assert.False(sawGlobalSuppress, "BakeAsync must suppress reflection probes per capture view, not via global store.SuppressProbes across awaits.");

            // 3. render.graph_snapshot must still reflect the main frame, NOT the last cubemap face capture!
            var snapAfter = (JsonObject?)await CallRpcAsync(app, "render.graph_snapshot");
            Assert.NotNull(snapAfter);
            Assert.Equal(viewsBefore, snapAfter["views"]!.ToJsonString());
            Assert.Equal(passesBefore, snapAfter["passes"]!.ToJsonString());
            var afterViews = snapAfter["views"]!.AsArray().Select(v => v!["id"]!.GetValue<string>()).ToArray();
            Assert.DoesNotContain(afterViews, id => id.StartsWith("icicle.probeCapture", StringComparison.Ordinal));

            // 4. Despawning the baked probe must prune its entry from ReflectionProbeRuntimeStore on next Extract/step.
            Assert.Equal(1, store.BakedCount);
            app.World.Despawn(sceneProbe);
            app.Step(1.0 / 60.0);
            Assert.Equal(0, store.BakedCount);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReflectionProbeBaker_DeviceLossMidBake_FailsCleanlyWithLostError()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.ReflectionProbe.Init(("halfExtents", new[] { 4f, 4f, 4f })));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.0f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            var encoders = 0;
            var dev = host.CurrentDevice!;
            dev.OnCreateCommandEncoder = () =>
            {
                if (Interlocked.Increment(ref encoders) == 2)
                    dev.TriggerLost();
            };

            var ex = await Assert.ThrowsAsync<IcicleError>(() =>
                ReflectionProbeBaker.BakeAsync(app, faceSize: 32));
            Assert.Equal(IcicleErrorCodes.Busy, ex.Code);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ReflectionProbe_ShearedTransform_ExactObbContainmentAndUndistortedBoxProjection()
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
            var sphereMesh = app.Assets.Create("icicle.mesh:shear_sphere", BakedMesh.FromMeshData(Primitives.CreateSphere(0.55f, 24, 16)));
            var mirrorMat = app.Assets.Create("icicle.material:shear_mirror", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(1.0, 1.0, 1.0, 1.0),
                    ["metallicFactor"] = JsonValue.Create(1.0),
                    ["roughnessFactor"] = JsonValue.Create(0.05),
                }));
            var greenEnv = app.Assets.Create("icicle.envMap:shear_green", BuildSolidEnvMap(new Vector3(0.05f, 3.0f, 0.05f)));

            // Non-uniformly scaled parent (2, 1, 1) + 45 deg Z-rotated child probe produces strong XY shear!
            var parent = app.World.Spawn(
                CoreComponents.Transform.Init(("scale", new[] { 2f, 1f, 1f })));
            var q45 = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI * 0.25f);
            app.World.Spawn(
                CoreComponents.ChildOf.Init(("parent", parent)),
                CoreComponents.Transform.Init(("rotation", new[] { q45.X, q45.Y, q45.Z, q45.W })),
                LightingComponents.ReflectionProbe.Init(
                    ("envMap", greenEnv),
                    ("halfExtents", new[] { 2f, 2f, 2f }),
                    ("blendDistance", 0.05f),
                    ("boxProjection", 1u)));

            // Local point (1.85, -1.85, 0) is strictly inside [-2,+2]^3, mapping to world (5.23, 0, 0).
            // With naive dot(axisX, p), |dot| ≈ 4.68 > halfExtents.X (3.16), falsely classifying it as OUTSIDE!
            var insideWorldPos = new Vector3(5.23f, 0f, 0f);
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { insideWorldPos.X, insideWorldPos.Y, insideWorldPos.Z })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", sphereMesh), ("material", mirrorMat)));

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "reinhard"), ("exposure", 0f)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { insideWorldPos.X, 0f, 2.4f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            // Unit verification on packed UBO: inv_row0..2 must be true inverse of [AxisX, AxisY, AxisZ].
            var extracted = app.World.GetObjectResource<ExtractedLightingData>(SceneLightingResources.ExtractedLighting)!;
            Assert.Single(extracted.ReflectionProbes);
            var probe = extracted.ReflectionProbes[0];
            var packed = ReflectionProbeRuntimeStore.PackUniforms(extracted.ReflectionProbes, static _ => (7u, 5f));
            var f = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(packed.AsSpan(16));
            var r0 = new Vector3(f[0], f[1], f[2]);
            var r1 = new Vector3(f[4], f[5], f[6]);
            var r2 = new Vector3(f[8], f[9], f[10]);
            Assert.InRange(Vector3.Dot(r0, probe.AxisX), 0.999f, 1.001f);
            Assert.InRange(Vector3.Dot(r0, probe.AxisY), -0.001f, 0.001f);
            Assert.InRange(Vector3.Dot(r1, probe.AxisX), -0.001f, 0.001f);
            Assert.InRange(Vector3.Dot(r1, probe.AxisY), 0.999f, 1.001f);
            Assert.InRange(Vector3.Dot(r2, probe.AxisZ), 0.999f, 1.001f);

            // GPU verification: mirror sphere inside sheared OBB reflects bright GREEN!
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "shear_probe.png" });
            var px = PixelAt(host.Images["shear_probe.png"], 32, 32);
            Assert.True(px.G > 120 && px.G > px.R + 50 && px.G > px.B + 50,
                $"Expected mirror sphere inside sheared ReflectionProbe OBB to reflect green, got {px}");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static async Task<(App App, Entity Sky)> StartSkyAppAsync(TestGpuHost host)
    {
        var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
        app.Assets.Create("icicle.mesh:test/thumb.mesh", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
        var sky = app.World.Spawn(LightingComponents.SkyEnvironment.Init(("mode", "gradient")));
        app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
            CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
            CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId)));
        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");
        app.Step(1.0 / 60.0);
        return (app, sky);
    }

    [Fact]
    public async Task MeshThumbnailKeepsTheMainViewEnvironmentMap()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var (app, _) = await StartSkyAppAsync(new TestGpuHost(gpu));
        try
        {
            var renderer = Renderer.Of(app);
            var cache = EnvMapCache.ForSession(renderer.Session, renderer.Pages, renderer.Textures);
            var bakes = cache.BakeCount;
            Assert.True(bakes > 0, "The gradient sky must bake an environment map.");

            await CallRpcAsync(app, "render.thumbnail", new JsonObject { ["ref"] = "icicle.mesh:test/thumb.mesh", ["size"] = 32, ["inline"] = "preview", ["file"] = false });
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");

            Assert.Equal(bakes, cache.BakeCount);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task RemovingTheWorldSkyReleasesTheEnvironmentMap()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var (app, sky) = await StartSkyAppAsync(new TestGpuHost(gpu));
        try
        {
            var renderer = Renderer.Of(app);
            var cache = EnvMapCache.ForSession(renderer.Session, renderer.Pages, renderer.Textures);
            var bakes = cache.BakeCount;

            app.World.Despawn(sky);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(("mode", "gradient")));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");

            Assert.Equal(bakes + 1, cache.BakeCount);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task SessionScopedGpuObjectsAreDisposedOnDeviceLoss()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);

        // 1. DdgiBinding cache disposes views, layout, sampler, and dummy group synchronously when GpuSession disposes.
        using (var rawSession = await GpuSession.CreateAsync(gpu))
        {
            var dev = new LoseableDevice(rawSession.Device);
            var viewsBefore = dev.ActiveViews;
            var layoutsBefore = dev.ActiveLayouts;
            var samplersBefore = dev.ActiveSamplers;

            using (var session = GpuSession.CreateBorrowed(dev))
            {
                _ = DdgiBinding.GetResources(session);
                Assert.Equal(viewsBefore + 3, dev.ActiveViews);
                Assert.Equal(layoutsBefore + 1, dev.ActiveLayouts);
                Assert.Equal(samplersBefore + 1, dev.ActiveSamplers);
            }

            Assert.Equal(viewsBefore, dev.ActiveViews);
            Assert.Equal(layoutsBefore, dev.ActiveLayouts);
            Assert.Equal(samplersBefore, dev.ActiveSamplers);
        }

        // 2. Sky HDRI resources, the composite sampler and the Thumbnail Studio go when Renderer tears down the lost session.
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            var dev = host.CurrentDevice!;
            var envHandle = app.Assets.Create("icicle.envMap:dispose_sky_env", BuildCompassEnvMap());
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(("mode", "hdri"), ("envMap", envHandle)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "reinhard")));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
            app.Assets.Create("icicle.mesh:test/dispose_thumb.mesh", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            const string fpDrawLayout = ForwardPlusRenderer.PathId + ".draw";
            var fpDrawLayoutsWithoutStudio = dev.ActiveLabeled(fpDrawLayout);
            await CallRpcAsync(app, "render.thumbnail", new JsonObject { ["ref"] = "icicle.mesh:test/dispose_thumb.mesh", ["size"] = 32, ["inline"] = "preview", ["file"] = false });
            Assert.Equal(fpDrawLayoutsWithoutStudio + 1, dev.ActiveLabeled(fpDrawLayout));
            foreach (var label in (string[])["icicle.sky.g0", "icicle.sky.layout", "icicle.gi.ddgi", "icicle.gi.ddgiSampler", "icicle.post.linear"])
                Assert.True(dev.ActiveLabeled(label) == 1, $"Expected one live \"{label}\" before the loss.");

            dev.TriggerLost();
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            foreach (var label in (string[])["icicle.sky.g0", "icicle.sky.layout", "icicle.gi.ddgi", "icicle.gi.ddgiSampler", "icicle.post.linear"])
                Assert.True(dev.ActiveLabeled(label) == 0, $"Expected \"{label}\" to be disposed with the lost session.");
            // Only the studio's renderer goes with the session; the main View's renderer is not torn down on loss.
            Assert.Equal(fpDrawLayoutsWithoutStudio, dev.ActiveLabeled(fpDrawLayout));
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static PluginDefinition StartupBakePlugin(int faceSize = 16)
    {
        IDisposable? sub = null;
        return new PluginDefinition(
            "test.startupBake",
            requires: [RenderPlugins.Default],
            startSync: (ctx, _) => sub = ReflectionProbeBaker.AttachStartupBake(ctx, faceSize),
            disposeSync: (_, _) =>
            {
                sub?.Dispose();
                sub = null;
            });
    }

    [Fact]
    public async Task StartupBakePump_ZeroUnbakedProbes_MarksDoneAndDoesNotAutoBakeLaterSpawnedProbe()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [StartupBakePlugin(16)],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            app.Step(1.0 / 60.0);

            // Scene had 0 unbaked probes once startup settled; spawning one later must not be auto-baked.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.ReflectionProbe.Init(("halfExtents", new[] { 4f, 4f, 4f })));
            for (var i = 0; i < 12; i++)
            {
                app.Step(1.0 / 60.0);
                await Task.Delay(5);
            }

            var store = app.World.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource)!;
            Assert.Equal(0, store.BakedCount);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task StartupBakePump_MidBakeExplicitClearOrBake_AbortsWithoutResurrectingOrOverwriting()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);

        // Case A: explicit Clear during mid-bake must not be resurrected when startup bake finishes.
        using (var host = new LoseableGpuHost(gpu))
        {
            var app = App.Create(new AppOptions(
                Plugins: [StartupBakePlugin(16)],
                Host: host));
            await app.StartAsync();
            try
            {
                await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
                app.World.Spawn(
                    CoreComponents.Transform.Init(),
                    LightingComponents.ReflectionProbe.Init(("halfExtents", new[] { 4f, 4f, 4f })));
                app.World.Spawn(
                    CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
                    CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                    CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

                var store = app.World.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource)!;
                app.Step(1.0 / 60.0);
                await CallRpcAsync(app, "render.ready");

                var cleared = false;
                var encodersInStep = 0;
                host.CurrentDevice!.OnCreateCommandEncoder = () =>
                {
                    if (!cleared && Interlocked.Increment(ref encodersInStep) >= 2)
                    {
                        cleared = true;
                        store.Clear();
                    }
                };
                for (var i = 0; i < 16; i++)
                {
                    encodersInStep = 0;
                    app.Step(1.0 / 60.0);
                    await Task.Delay(5);
                }
                host.CurrentDevice!.OnCreateCommandEncoder = null;

                Assert.True(cleared, "Expected startup bake to begin capturing a probe face.");
                Assert.Equal(0, store.BakedCount);
            }
            finally
            {
                await app.DisposeAsync();
            }
        }

        // Case B: explicit SetBaked during mid-bake must not be overwritten when startup bake finishes.
        using (var host = new LoseableGpuHost(gpu))
        {
            var app = App.Create(new AppOptions(
                Plugins: [StartupBakePlugin(16)],
                Host: host));
            await app.StartAsync();
            try
            {
                await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
                var probe = app.World.Spawn(
                    CoreComponents.Transform.Init(),
                    LightingComponents.ReflectionProbe.Init(("halfExtents", new[] { 4f, 4f, 4f })));
                app.World.Spawn(
                    CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
                    CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                    CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

                var store = app.World.GetObjectResource<ReflectionProbeRuntimeStore>(ReflectionProbeRuntimeStore.Resource)!;
                var manualEnv = BuildSolidEnvMap(new Vector3(0.1f, 0.2f, 3.0f));
                app.Step(1.0 / 60.0);
                await CallRpcAsync(app, "render.ready");

                var injected = false;
                var encodersInStep = 0;
                host.CurrentDevice!.OnCreateCommandEncoder = () =>
                {
                    if (!injected && Interlocked.Increment(ref encodersInStep) >= 2)
                    {
                        injected = true;
                        store.SetBaked(probe.Raw, manualEnv);
                    }
                };
                for (var i = 0; i < 16; i++)
                {
                    encodersInStep = 0;
                    app.Step(1.0 / 60.0);
                    await Task.Delay(5);
                }
                host.CurrentDevice!.OnCreateCommandEncoder = null;

                Assert.True(injected, "Expected startup bake to begin capturing a probe face.");
                Assert.Same(manualEnv, store.GetBaked(probe.Raw));
            }
            finally
            {
                await app.DisposeAsync();
            }
        }
    }

    [Fact]
    public async Task StartupBakePump_ExecutesInsideStepGate_SerializedWithBetweenSteps()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var host = new LoseableGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [StartupBakePlugin(16)],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.ReflectionProbe.Init(("halfExtents", new[] { 4f, 4f, 4f })));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");

            var checkedCapture = false;
            var enteredConcurrently = false;
            Task? betweenTask = null;
            var encodersInStep = 0;
            host.CurrentDevice!.OnCreateCommandEncoder = () =>
            {
                // The 2nd command encoder in a Step is StartupBakePump's probe face render (after main RenderFrameSystem).
                if (!checkedCapture && Interlocked.Increment(ref encodersInStep) == 2)
                {
                    checkedCapture = true;
                    var inCapture = true;
                    using var started = new ManualResetEventSlim(false);
                    betweenTask = Task.Run(() =>
                    {
                        started.Set();
                        app.BetweenSteps(() =>
                        {
                            if (Volatile.Read(ref inCapture))
                                Volatile.Write(ref enteredConcurrently, true);
                        });
                    });
                    started.Wait(TimeSpan.FromSeconds(1));
                    // Give BetweenSteps a window to enter if _stepGate is NOT held during StartupBakePump.
                    Thread.Sleep(50);
                    Volatile.Write(ref inCapture, false);
                }
            };

            for (var i = 0; i < 16 && !checkedCapture; i++)
            {
                encodersInStep = 0;
                app.Step(1.0 / 60.0);
                await Task.Delay(5);
            }
            host.CurrentDevice!.OnCreateCommandEncoder = null;

            Assert.True(checkedCapture, "Expected StartupBakePump to render a probe face.");
            Assert.NotNull(betweenTask);
            await betweenTask!.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(Volatile.Read(ref enteredConcurrently), "StartupBakePump rendered outside App._stepGate, racing with BetweenSteps.");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
