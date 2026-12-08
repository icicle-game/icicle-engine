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
        public int CreatedViews => Volatile.Read(ref _createdViews);
        public int ActiveViews => Volatile.Read(ref _createdViews) - Volatile.Read(ref _disposedViews);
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
        public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => inner.CreateSampler(descriptor);
        public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => inner.CreateBindGroupLayout(descriptor);
        public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor) => inner.CreatePipelineLayout(descriptor);
        public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) => inner.CreateBindGroup(descriptor);
        public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => inner.CreateShaderModule(descriptor);
        public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipeline(descriptor);
        public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipelineAsync(descriptor);
        public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipeline(descriptor);
        public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipelineAsync(descriptor);
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => inner.CreateCommandEncoder(descriptor);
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
}
