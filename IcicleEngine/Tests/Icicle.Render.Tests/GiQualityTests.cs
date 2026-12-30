using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.Textures;
using Icicle.Render.VisibilityBuffer;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class GiQualityTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-gi-quality";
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

    private static JsonArray Vec(params double[] values)
    {
        var arr = new JsonArray();
        foreach (var v in values) arr.Add((JsonNode?)JsonValue.Create(v));
        return arr;
    }

    private static float[] LookAtRotationQuat(Vector3 eye, Vector3 target)
    {
        var fwd = Vector3.Normalize(target - eye);
        var up = Vector3.UnitY;
        var right = Vector3.Normalize(Vector3.Cross(fwd, up));
        var trueUp = Vector3.Cross(right, fwd);
        // Right-handed camera basis: +X right, +Y up, -Z forward.
        var m = new Matrix4x4(
            right.X, right.Y, right.Z, 0f,
            trueUp.X, trueUp.Y, trueUp.Z, 0f,
            -fwd.X, -fwd.Y, -fwd.Z, 0f,
            0f, 0f, 0f, 1f);
        var q = Quaternion.CreateFromRotationMatrix(m);
        return [q.X, q.Y, q.Z, q.W];
    }

    private static (double R, double G, double B) AverageRegionRgb(RgbaImage img, int x0, int y0, int x1, int y1)
    {
        double sr = 0, sg = 0, sb = 0;
        var count = 0;
        for (var y = y0; y <= y1; y++)
        {
            for (var x = x0; x <= x1; x++)
            {
                var i = (y * img.Width + x) * 4;
                sr += img.Pixels[i];
                sg += img.Pixels[i + 1];
                sb += img.Pixels[i + 2];
                count++;
            }
        }
        return count > 0 ? (sr / count, sg / count, sb / count) : (0, 0, 0);
    }

    private static void AssertNoFailedPipelines(App app)
    {
        foreach (var (key, pipe) in Renderer.Of(app).Session.Pipelines.Entries())
        {
            Assert.True(
                pipe.Status != PipelineStatus.Failed,
                $"Pipeline {key} failed: {string.Join("; ", pipe.Diagnostics.Select(d => d.Message))}");
        }
    }

    [Fact]
    public async Task DdgiThinWallSuppressesLightLeakIntoDarkEnclosedRoomWhileBrightRoomStaysLit()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, GiPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });

            var boxMesh = app.Assets.Create("icicle.mesh:tw_box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var whiteMat = app.Assets.Create("icicle.material:tw_white", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.85, 0.85, 0.85, 1.0),
                    ["roughnessFactor"] = JsonValue.Create(0.95),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                }));
            var brightEmissiveMat = app.Assets.Create("icicle.material:tw_emissive", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.1, 0.1, 0.1, 1.0),
                    ["roughnessFactor"] = JsonValue.Create(1.0),
                    ["emissiveFactor"] = Vec(16.0, 0.0, 0.0),
                }));

            // Zero sun and zero sky/ground ambient so all illumination comes strictly from DDGI.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f)));
            app.World.Spawn(
                LightingComponents.SkyEnvironment.Init(
                    ("mode", "solid"),
                    ("zenithColor", new[] { 0f, 0f, 0f }),
                    ("horizonColor", new[] { 0f, 0f, 0f }),
                    ("groundColor", new[] { 0f, 0f, 0f }),
                    ("ambientIntensity", 0f)));
            app.World.Spawn(
                LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));

            void SpawnWall(float[] pos, float[] scale, uint mat) =>
                app.World.Spawn(
                    CoreComponents.Transform.Init(("translation", pos), ("scale", scale)),
                    MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", mat)));

            // Thin separating wall at x = 0.4 (thickness 0.4m, sitting between bright probes at x = 0 and dark probes at x = 1).
            // Plus a thin floor-wall junction block so corner probes deactivate and JFA-fallback diagonally (> 1.01 cells).
            SpawnWall([0.4f, 1.5f, 0f], [0.4f, 4.0f, 7.0f], whiteMat);

            // Sealed dark room on x in [+0.6, +3.5], y in [0, 3.0], z in [-3, +3].
            SpawnWall([0f, -0.25f, 0f], [8.0f, 0.5f, 7.0f], whiteMat);   // shared floor
            SpawnWall([0f, 3.25f, 0f], [8.0f, 0.5f, 7.0f], whiteMat);    // shared ceiling
            SpawnWall([3.75f, 1.5f, 0f], [0.5f, 4.0f, 7.0f], whiteMat);  // dark room back wall
            SpawnWall([0f, 1.5f, -3.25f], [8.0f, 4.0f, 0.5f], whiteMat); // side wall -Z
            SpawnWall([0f, 1.5f, 3.25f], [8.0f, 4.0f, 0.5f], whiteMat);  // side wall +Z

            // Bright room emissive wall at x = -2.2 facing the thin wall.
            SpawnWall([-2.2f, 1.5f, 0f], [0.5f, 3.5f, 6.0f], brightEmissiveMat);

            // Camera inside dark room looking down at the dark floor + dark side of the thin wall (x = 0.6..1.2, y = 0..1).
            var darkEye = new Vector3(2.2f, 1.4f, 0f);
            var darkTarget = new Vector3(0.65f, 0.15f, 0f);
            var cam = app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { darkEye.X, darkEye.Y, darkEye.Z }),
                    ("rotation", LookAtRotationQuat(darkEye, darkTarget))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            app.World.InsertResource(
                GiPlugin.GlobalIllumination,
                ("enabled", 1u),
                ("preset", "low"),
                ("hysteresis", 0.4f),
                ("giIntensity", 1.0f),
                ("bounceIntensity", 0.5f));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            for (var i = 0; i < 12; i++) app.Step(1.0 / 60.0);
            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error: {err?.Message}");
            AssertNoFailedPipelines(app);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "dark_side.png" });
            var darkImg = host.Images["dark_side.png"];
            var darkCenter = AverageRegionRgb(darkImg, 16, 16, 47, 47);
            byte darkMaxR = 0;
            for (var i = 0; i < darkImg.Pixels.Length; i += 4)
                if (darkImg.Pixels[i] > darkMaxR) darkMaxR = darkImg.Pixels[i];

            // Move camera into the bright room looking at the bright side of the thin wall (x = 0.2) and bright floor.
            var brightEye = new Vector3(-1.4f, 1.2f, 1.4f);
            var brightTarget = new Vector3(0.2f, 0.8f, 0f);
            app.World.Insert(
                cam,
                CoreComponents.Transform.Init(
                    ("translation", new[] { brightEye.X, brightEye.Y, brightEye.Z }),
                    ("rotation", LookAtRotationQuat(brightEye, brightTarget))));
            for (var i = 0; i < 12; i++) app.Step(1.0 / 60.0);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "bright_side.png" });
            var brightImg = host.Images["bright_side.png"];
            var brightCenter = AverageRegionRgb(brightImg, 16, 16, 47, 47);

            // Bright side of thin wall must be strongly lit red by DDGI from the emissive wall.
            Assert.True(
                brightCenter.R > 120.0 && brightCenter.R > brightCenter.B * 2.5,
                $"Expected bright side of thin wall to be strongly red-lit by DDGI, got RGB=({brightCenter.R:F1}, {brightCenter.G:F1}, {brightCenter.B:F1}).");

            // Dark room behind thin wall must suppress cross-wall DDGI leakage dramatically.
            Assert.True(
                darkCenter.R < 3.0 && darkMaxR < 10,
                $"Expected dark side behind thin wall to stay dark (avg R < 3, max R < 10), got avg RGB=({darkCenter.R:F1}, {darkCenter.G:F1}, {darkCenter.B:F1}), maxR={darkMaxR} vs bright R={brightCenter.R:F1}.");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task DdgiDynamicPointAndSpotLightsProduceIndirectBounceOnForwardPlusAndVisibilityBuffer()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, VisibilityBufferPlugin.Plugin, GiPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 48, ["height"] = 48 });

            var boxMesh = app.Assets.Create("icicle.mesh:dl_box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var whiteMat = app.Assets.Create("icicle.material:dl_white", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.85, 0.85, 0.85, 1.0),
                    ["roughnessFactor"] = JsonValue.Create(0.95),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                }));

            // Zero primary sun and zero ambient sky/ground so ONLY dynamic PointLight/SpotLight DDGI bounce can light Wall B.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f)));
            app.World.Spawn(
                LightingComponents.SkyEnvironment.Init(
                    ("mode", "solid"),
                    ("zenithColor", new[] { 0f, 0f, 0f }),
                    ("horizonColor", new[] { 0f, 0f, 0f }),
                    ("groundColor", new[] { 0f, 0f, 0f }),
                    ("ambientIntensity", 0f)));
            app.World.Spawn(
                LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));

            void SpawnWall(float[] pos, float[] scale) =>
                app.World.Spawn(
                    CoreComponents.Transform.Init(("translation", pos), ("scale", scale)),
                    MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", whiteMat)));

            // Wall A at x = -2.0 (directly hit by PointLight & SpotLight).
            SpawnWall([-2.25f, 1.5f, 0f], [0.5f, 4.0f, 6.0f]);
            // Wall B at x = +1.6 (strictly outside both lights' ranges -> zero direct light!).
            SpawnWall([1.85f, 1.5f, 0f], [0.5f, 4.0f, 6.0f]);
            // Floor and ceiling enclosing bounce energy.
            SpawnWall([0f, -0.25f, 0f], [6.0f, 0.5f, 6.0f]);
            SpawnWall([0f, 3.25f, 0f], [6.0f, 0.5f, 6.0f]);

            // Red PointLight at (-1.0, 1.2, 0) with range 2.3m (reaches Wall A at x=-2.0, cannot reach Wall B at x=+1.6).
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -1.0f, 1.2f, 0f })),
                LightingComponents.PointLight.Init(
                    ("color", new[] { 1f, 0f, 0f }),
                    ("intensity", 45f),
                    ("range", 2.3f)));

            // Green SpotLight at (-0.8, 2.0, 0) aimed at Wall A (-2.0, 1.0, 0) with range 2.3m (out of range & facing away from Wall B).
            var spotEye = new Vector3(-0.8f, 2.0f, 0f);
            var spotTarget = new Vector3(-2.0f, 1.0f, 0f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { spotEye.X, spotEye.Y, spotEye.Z }),
                    ("rotation", LookAtRotationQuat(spotEye, spotTarget))),
                LightingComponents.SpotLight.Init(
                    ("color", new[] { 0f, 1f, 0f }),
                    ("intensity", 60f),
                    ("range", 2.3f),
                    ("innerAngle", 0.5f),
                    ("outerAngle", 0.9f)));

            // Camera looking directly at indirectly-lit Wall B (x = +1.6).
            var camEye = new Vector3(-0.1f, 1.2f, 0f);
            var camTarget = new Vector3(1.6f, 1.2f, 0f);
            var cam = app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { camEye.X, camEye.Y, camEye.Z }),
                    ("rotation", LookAtRotationQuat(camEye, camTarget))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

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
            for (var i = 0; i < 10; i++) app.Step(1.0 / 60.0);
            var errFp = await device.PopErrorScopeAsync();
            Assert.True(errFp is null, $"Forward+ WebGPU validation error: {errFp?.Message}");
            AssertNoFailedPipelines(app);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "dyn_fp.png" });
            var fpRgb = AverageRegionRgb(host.Images["dyn_fp.png"], 12, 12, 35, 35);

            // Switch to VisibilityBuffer and verify zero validation errors + matching indirect bounce.
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", VisibilityBufferRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));
            device.PushErrorScope(GpuErrorFilter.Validation);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            for (var i = 0; i < 4; i++) app.Step(1.0 / 60.0);
            var errVb = await device.PopErrorScopeAsync();
            Assert.True(errVb is null, $"VisibilityBuffer WebGPU validation error: {errVb?.Message}");
            AssertNoFailedPipelines(app);

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "dyn_vb.png" });
            var vbRgb = AverageRegionRgb(host.Images["dyn_vb.png"], 12, 12, 35, 35);

            // Both red (PointLight) and green (SpotLight) must produce clear DDGI indirect bounce on Wall B.
            Assert.True(
                fpRgb.R > 40.0 && fpRgb.G > 30.0 && fpRgb.B < 5.0,
                $"Expected Forward+ DDGI dynamic bounce RGB with R>40, G>30, B<5, got ({fpRgb.R:F1}, {fpRgb.G:F1}, {fpRgb.B:F1}).");
            Assert.True(
                vbRgb.R > 40.0 && vbRgb.G > 30.0 && vbRgb.B < 5.0,
                $"Expected VisibilityBuffer DDGI dynamic bounce RGB with R>40, G>30, B<5, got ({vbRgb.R:F1}, {vbRgb.G:F1}, {vbRgb.B:F1}).");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    private static float[] BoxMatrix(float tx, float ty, float tz, float sx, float sy, float sz) =>
        [sx, 0f, 0f, tx, 0f, sy, 0f, ty, 0f, 0f, sz, tz];

    private static (double MeanR, double MeanG, double MeanB, double NonZeroFrac, double StdDevR) SampleBoxTopFaceStats(
        LightmapBakeResult result,
        ulong instanceId)
    {
        var alloc = result.Allocations[instanceId];
        var atlas = result.Atlases[alloc.Atlas];
        var size = atlas.Size;
        var rx = (int)Math.Round(alloc.St.OffsetU * size);
        var ry = (int)Math.Round(alloc.St.OffsetV * size);
        var cs = alloc.WidthPx;
        // Primitives.CreateBox places face 4 (+Y top face) at col = 1, row = 1 in UV1: u in [1/3, 2/3], v in [0.5, 1.0].
        var u0 = rx + (int)Math.Ceiling((1.0 / 3.0 + 0.05) * cs);
        var u1 = rx + (int)Math.Floor((2.0 / 3.0 - 0.05) * cs);
        var v0 = ry + (int)Math.Ceiling((0.5 + 0.08) * cs);
        var v1 = ry + (int)Math.Floor((1.0 - 0.08) * cs);
        var vals = new List<double>();
        double sr = 0, sg = 0, sb = 0;
        var nonZero = 0;
        for (var y = v0; y <= v1; y++)
        {
            for (var x = u0; x <= u1; x++)
            {
                var o = (y * size + x) * 3;
                double r = atlas.Linear[o], g = atlas.Linear[o + 1], b = atlas.Linear[o + 2];
                sr += r; sg += g; sb += b;
                vals.Add(r);
                if (r > 1e-4) nonZero++;
            }
        }
        var n = Math.Max(1, vals.Count);
        var meanR = sr / n;
        double varSum = 0;
        foreach (var v in vals) varSum += (v - meanR) * (v - meanR);
        return (meanR, sg / n, sb / n, (double)nonZero / n, Math.Sqrt(varSum / n));
    }

    [Fact]
    public void ALightProbeFollowsLightFromSurfaceToSurfaceAsOftenAsTheBakeSays()
    {
        // A closed room of 4 m whose walls reflect half of the light of the lamp in its middle.
        var wall = Primitives.CreateBox(0.5f, 0.5f, 0.5f);
        LightmapBakeInstance Wall(ulong id, Vector3 at, Vector3 size) =>
            new() { Id = id, Mesh = wall, World = BoxMatrix(at.X, at.Y, at.Z, size.X, size.Y, size.Z), Albedo = (0.5f, 0.5f, 0.5f), ReceiveLightmap = false };
        float Light(int bounces) => LightmapBaker.SampleProbes(
            LightmapBaker.Bake(new LightmapBakeInput
            {
                Instances =
                [
                    Wall(1, new(0f, -2.1f, 0f), new(4.4f, 0.2f, 4.4f)), Wall(2, new(0f, 2.1f, 0f), new(4.4f, 0.2f, 4.4f)),
                    Wall(3, new(-2.1f, 0f, 0f), new(0.2f, 4.4f, 4.4f)), Wall(4, new(2.1f, 0f, 0f), new(0.2f, 4.4f, 4.4f)),
                    Wall(5, new(0f, 0f, -2.1f), new(4.4f, 4.4f, 0.2f)), Wall(6, new(0f, 0f, 2.1f), new(4.4f, 4.4f, 0.2f)),
                ],
                Lights = [SceneLight.Point(Vector3.Zero, new(20f), 50f)],
                SkyColor = (0f, 0f, 0f),
                GroundColor = (0f, 0f, 0f),
                ImportanceVolumes = [new([-1f, -1f, -1f, 1f, 1f, 1f], 1f, 1f)],
                Settings = new LightmapBakeSettings { Samples = 32, Bounces = bounces },
            }).Probes, (0f, 0f, 0f)).Irradiance.R;

        var (none, once, twice, often) = (Light(0), Light(1), Light(2), Light(3));
        Assert.Equal(0f, none);
        Assert.True(once > 0.1f, $"The walls send {once} to the middle.");
        // Every further reflection adds half of what the one before it added, as nothing leaves the room.
        Assert.InRange((twice - once) / once, 0.4f, 0.6f);
        Assert.InRange((often - twice) / (twice - once), 0.4f, 0.6f);
    }

    [Fact]
    public void EachImportanceVolumeHasLightProbesAsCloseAsItSays()
    {
        var input = new LightmapBakeInput
        {
            Instances = [new() { Id = 1, Mesh = Primitives.CreatePlane(60, 20), World = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0], ReceiveLightmap = false }],
            // One asks for 1 m, one for 5 m, and one leaves it to the settings.
            ImportanceVolumes = [new([-25f, 0f, -5f, -15f, 5f, 5f], 1f, 5f), new([-5f, 0f, -5f, 5f, 5f, 5f], 1f, 1f), new([15f, 0f, -5f, 25f, 5f, 5f], 1f, 0f)],
            Settings = new LightmapBakeSettings { Samples = 1, ProbeSpacing = 2.5f, ProbeBudget = 4096 },
        };
        var probes = LightmapBaker.Bake(input).Probes;

        Assert.Equal([(1f, -5f), (5f, -25f), (2.5f, -25f)], probes.Select(static grid => (grid.Spacing.X, grid.Origin.X)));
        // The last one lies around all of them and also lights what is between them.
        Assert.True(LightmapBaker.SampleProbes(probes, (10f, 1f, 0f)).InsideBounds);
        Assert.False(LightmapBaker.SampleProbes(probes, (40f, 1f, 0f)).InsideBounds);

        // One Volume with a wish of its own needs no second grid around it, and neither does one inside it that asks for less.
        var one = input with { ImportanceVolumes = [new([-5f, 0f, -5f, 5f, 5f, 5f], 1f, 1f), new([-1f, 0f, -1f, 1f, 1f, 1f], 1f, 2f)] };
        Assert.Equal([1f], LightmapBaker.Bake(one).Probes.Select(static grid => grid.Spacing.X));
    }

    [Fact]
    public void LightmapBakerEmissiveStripNeeIlluminatesCornellBoxAtZeroAndOneBounceWithCastShadowTrueAndFalse()
    {
        var box = Primitives.CreateBox(0.5f, 0.5f, 0.5f);

        LightmapBakeInput BuildCornell(int bounces, bool stripCastShadow) => new()
        {
            Instances =
            [
                // Floor (id = 1)
                new LightmapBakeInstance { Id = 1, Mesh = box, World = BoxMatrix(0f, -0.1f, 0f, 4.2f, 0.2f, 4.2f), Albedo = (0.8f, 0.8f, 0.8f), ReceiveLightmap = true },
                // Ceiling
                new LightmapBakeInstance { Id = 2, Mesh = box, World = BoxMatrix(0f, 4.1f, 0f, 4.2f, 0.2f, 4.2f), Albedo = (0.8f, 0.8f, 0.8f), ReceiveLightmap = false },
                // Left wall (red)
                new LightmapBakeInstance { Id = 3, Mesh = box, World = BoxMatrix(-2.1f, 2.0f, 0f, 0.2f, 4.2f, 4.2f), Albedo = (0.85f, 0.1f, 0.1f), ReceiveLightmap = false },
                // Right wall (blue)
                new LightmapBakeInstance { Id = 4, Mesh = box, World = BoxMatrix(2.1f, 2.0f, 0f, 0.2f, 4.2f, 4.2f), Albedo = (0.1f, 0.1f, 0.85f), ReceiveLightmap = false },
                // Back & front walls
                new LightmapBakeInstance { Id = 5, Mesh = box, World = BoxMatrix(0f, 2.0f, -2.1f, 4.2f, 4.2f, 0.2f), Albedo = (0.8f, 0.8f, 0.8f), ReceiveLightmap = false },
                new LightmapBakeInstance { Id = 6, Mesh = box, World = BoxMatrix(0f, 2.0f, 2.1f, 4.2f, 4.2f, 0.2f), Albedo = (0.8f, 0.8f, 0.8f), ReceiveLightmap = false },
                // Thin emissive ceiling strip mounted flush with the ceiling (bottom face at y = 3.96, area = 0.8 * 0.15 = 0.12 m^2)
                new LightmapBakeInstance
                {
                    Id = 7,
                    Mesh = box,
                    World = BoxMatrix(0f, 3.99f, 0f, 0.8f, 0.06f, 0.15f),
                    Albedo = (0f, 0f, 0f),
                    Emissive = (25f, 25f, 25f),
                    CastShadow = stripCastShadow,
                    ReceiveLightmap = false,
                },
            ],
            SkyColor = (0f, 0f, 0f),
            GroundColor = (0f, 0f, 0f),
            Settings = new LightmapBakeSettings
            {
                AtlasSize = 128,
                TexelsPerUnit = 6f,
                Samples = 32,
                Bounces = bounces,
                BakeDirect = false,
                ProbeSpacing = 1.2f,
                Denoise = false,
            },
        };

        // 1. bounces = 0 must still evaluate direct emissive NEE smoothly with low variance.
        var bake0 = LightmapBaker.Bake(BuildCornell(bounces: 0, stripCastShadow: true));
        var floor0 = SampleBoxTopFaceStats(bake0, 1);
        Assert.True(floor0.MeanR > 0.02, $"Expected bounces=0 emissive NEE floor MeanR > 0.02, got {floor0.MeanR:F5}.");
        Assert.True(floor0.NonZeroFrac >= 0.99, $"Expected bounces=0 floor NonZeroFrac >= 0.99, got {floor0.NonZeroFrac:F3}.");
        Assert.True(floor0.StdDevR / floor0.MeanR < 0.45, $"Expected low-variance bounces=0 emissive NEE (CV < 0.45), got CV={floor0.StdDevR / floor0.MeanR:F3}.");

        var probeCenter0 = LightmapBaker.SampleProbes(bake0.Probes, (0f, 2.0f, 0f));
        Assert.True(probeCenter0.Irradiance.R > 0.02f, $"Expected bounces=0 center probe R > 0.02, got {probeCenter0.Irradiance.R:F5}.");

        // 2. bounces = 1 adds colored wall bounce on top of direct emissive NEE, and is bit-exact deterministic.
        var bake1A = LightmapBaker.Bake(BuildCornell(bounces: 1, stripCastShadow: true));
        var bake1B = LightmapBaker.Bake(BuildCornell(bounces: 1, stripCastShadow: true));
        Assert.Equal(bake1A.Atlases[0].Linear, bake1B.Atlases[0].Linear);
        Assert.Equal(bake1A.Probes[0].Irradiance, bake1B.Probes[0].Irradiance);

        var floor1 = SampleBoxTopFaceStats(bake1A, 1);
        Assert.True(floor1.MeanR > floor0.MeanR * 1.1, $"Expected bounces=1 floor MeanR ({floor1.MeanR:F5}) > bounces=0 ({floor0.MeanR:F5}) * 1.1.");
        Assert.True(floor1.NonZeroFrac >= 0.99, $"Expected bounces=1 floor NonZeroFrac >= 0.99, got {floor1.NonZeroFrac:F3}.");
        Assert.True(floor1.StdDevR / floor1.MeanR < 0.45, $"Expected low-variance bounces=1 floor (CV < 0.45), got CV={floor1.StdDevR / floor1.MeanR:F3}.");

        var probeLeft = LightmapBaker.SampleProbes(bake1A.Probes, (-1.3f, 1.5f, 0f));
        var probeRight = LightmapBaker.SampleProbes(bake1A.Probes, (1.3f, 1.5f, 0f));
        Assert.True(probeLeft.Irradiance.R > probeLeft.Irradiance.B * 1.12f, $"Expected left probe near red wall to tint red, got {probeLeft.Irradiance}.");
        Assert.True(probeRight.Irradiance.B > probeRight.Irradiance.R * 1.12f, $"Expected right probe near blue wall to tint blue, got {probeRight.Irradiance}.");

        // 3. castShadow = false emissive strip still emits light into texels & probes, without casting shadows on analytical lights.
        var bakeNoShadow = LightmapBaker.Bake(BuildCornell(bounces: 1, stripCastShadow: false));
        var floorNoShadow = SampleBoxTopFaceStats(bakeNoShadow, 1);
        Assert.True(floorNoShadow.MeanR > 0.03, $"Expected castShadow=false emissive strip to illuminate floor (MeanR > 0.03), got {floorNoShadow.MeanR:F5}.");
        var probeNoShadow = LightmapBaker.SampleProbes(bakeNoShadow.Probes, (0f, 2.0f, 0f));
        Assert.True(probeNoShadow.Irradiance.R > 0.02f, $"Expected castShadow=false emissive strip to illuminate center probe (R > 0.02), got {probeNoShadow.Irradiance.R:F5}.");

        // Verify a castShadow=false emissive blocker does NOT shadow a direct sun light onto the floor.
        var shadowCheck = LightmapBaker.Bake(new LightmapBakeInput
        {
            Instances =
            [
                new LightmapBakeInstance { Id = 1, Mesh = box, World = BoxMatrix(0f, -0.1f, 0f, 2.0f, 0.2f, 2.0f), Albedo = (1f, 1f, 1f), ReceiveLightmap = true },
                new LightmapBakeInstance { Id = 2, Mesh = box, World = BoxMatrix(0f, 1.5f, 0f, 4.0f, 0.1f, 4.0f), Albedo = (0f, 0f, 0f), Emissive = (0.01f, 0.01f, 0.01f), CastShadow = false, ReceiveLightmap = false },
            ],
            Lights = [SceneLight.Directional(Vector3.UnitY, new(3.14159f))],
            SkyColor = (0f, 0f, 0f),
            GroundColor = (0f, 0f, 0f),
            Settings = new LightmapBakeSettings { AtlasSize = 64, TexelsPerUnit = 6f, Samples = 8, Bounces = 0, BakeDirect = true, Denoise = false },
        });
        var floorDirect = SampleBoxTopFaceStats(shadowCheck, 1);
        Assert.True(floorDirect.MeanR > 0.9, $"Expected castShadow=false emissive mesh NOT to block direct sun (MeanR > 0.9), got {floorDirect.MeanR:F4}.");
    }

    private static BakedTexture SolidRgbaTexture(byte r, byte g, byte b, byte a, TextureColorSpace cs)
    {
        var pixels = new byte[2 * 2 * 4];
        for (var i = 0; i < pixels.Length; i += 4)
        {
            pixels[i] = r;
            pixels[i + 1] = g;
            pixels[i + 2] = b;
            pixels[i + 3] = a;
        }
        return new BakedTexture
        {
            ColorSpace = cs,
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.LinearRepeat,
            SourceSize = (2, 2),
            Width = 2,
            Height = 2,
            Levels = [pixels, pixels[..4]],
        };
    }

    private static BakedMesh BuildTwoSectionBoxMesh(string mat0Ref, string mat1Ref, Vector3 offset0, Vector3 offset1)
    {
        var boxA = Primitives.CreateBox(0.4f, 0.2f, 0.4f);
        var boxB = Primitives.CreateBox(0.4f, 0.2f, 0.4f);
        var vCountA = boxA.Positions.Length / 3;
        var vCountB = boxB.Positions.Length / 3;

        var positions = new float[(vCountA + vCountB) * 3];
        for (var i = 0; i < vCountA; i++)
        {
            positions[i * 3] = boxA.Positions[i * 3] + offset0.X;
            positions[i * 3 + 1] = boxA.Positions[i * 3 + 1] + offset0.Y;
            positions[i * 3 + 2] = boxA.Positions[i * 3 + 2] + offset0.Z;
        }
        for (var i = 0; i < vCountB; i++)
        {
            var dst = (vCountA + i) * 3;
            positions[dst] = boxB.Positions[i * 3] + offset1.X;
            positions[dst + 1] = boxB.Positions[i * 3 + 1] + offset1.Y;
            positions[dst + 2] = boxB.Positions[i * 3 + 2] + offset1.Z;
        }

        var normals = new float[boxA.Normals.Length + boxB.Normals.Length];
        Array.Copy(boxA.Normals, 0, normals, 0, boxA.Normals.Length);
        Array.Copy(boxB.Normals, 0, normals, boxA.Normals.Length, boxB.Normals.Length);

        var attrs = new uint[boxA.Attributes.Length + boxB.Attributes.Length];
        Array.Copy(boxA.Attributes, 0, attrs, 0, boxA.Attributes.Length);
        Array.Copy(boxB.Attributes, 0, attrs, boxA.Attributes.Length, boxB.Attributes.Length);

        var clusterVerts = new uint[boxA.ClusterVertices.Length + boxB.ClusterVertices.Length];
        Array.Copy(boxA.ClusterVertices, 0, clusterVerts, 0, boxA.ClusterVertices.Length);
        for (var i = 0; i < boxB.ClusterVertices.Length; i++)
            clusterVerts[boxA.ClusterVertices.Length + i] = boxB.ClusterVertices[i] + (uint)vCountA;

        var clusterTris = new byte[boxA.ClusterTriangles.Length + boxB.ClusterTriangles.Length];
        Array.Copy(boxA.ClusterTriangles, 0, clusterTris, 0, boxA.ClusterTriangles.Length);
        Array.Copy(boxB.ClusterTriangles, 0, clusterTris, boxA.ClusterTriangles.Length, boxB.ClusterTriangles.Length);

        var clustersA = boxA.Clusters.Length / 4;
        var clustersB = boxB.Clusters.Length / 4;
        var clusters = new uint[(clustersA + clustersB) * 4];
        Array.Copy(boxA.Clusters, 0, clusters, 0, boxA.Clusters.Length);
        for (var c = 0; c < clustersB; c++)
        {
            var src = c * 4;
            var dst = (clustersA + c) * 4;
            clusters[dst] = boxB.Clusters[src] + (uint)boxA.ClusterVertices.Length;
            clusters[dst + 1] = boxB.Clusters[src + 1] + (uint)boxA.ClusterTriangles.Length;
            clusters[dst + 2] = boxB.Clusters[src + 2];
            clusters[dst + 3] = boxB.Clusters[src + 3];
        }

        var clusterBounds = new float[boxA.ClusterBounds.Length + boxB.ClusterBounds.Length];
        Array.Copy(boxA.ClusterBounds, 0, clusterBounds, 0, boxA.ClusterBounds.Length);
        Array.Copy(boxB.ClusterBounds, 0, clusterBounds, boxA.ClusterBounds.Length, boxB.ClusterBounds.Length);

        var sec0 = new MeshSection(0, clustersA);
        var sec1 = new MeshSection(clustersA, clustersB);
        var bSec0 = new BakedMeshSection(mat0Ref, 0, clustersA);
        var bSec1 = new BakedMeshSection(mat1Ref, clustersA, clustersB);
        return new BakedMesh
        {
            Bounds = [-3f, -1f, -3f, 3f, 3f, 3f],
            Sections = [sec0, sec1],
            BakedSections = [bSec0, bSec1],
            Clusters = clusters,
            ClusterBounds = clusterBounds,
            ClusterVertices = clusterVerts,
            ClusterTriangles = clusterTris,
            Positions = positions,
            Normals = normals,
            Attributes = attrs,
        };
    }

    [Fact]
    public async Task LightmapPluginBakesUnlitTexturedAndMultiSectionEntitiesFromWorld()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 48, ["height"] = 48 });

            var boxMesh = app.Assets.Create("icicle.mesh:lm4_box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var greenTexRef = "icicle.texture:lm4_green_srgb";
            app.Assets.Create(greenTexRef, SolidRgbaTexture(0, 255, 0, 255, TextureColorSpace.Srgb));
            var blueTexRef = "icicle.texture:lm4_blue_srgb";
            app.Assets.Create(blueTexRef, SolidRgbaTexture(0, 0, 255, 255, TextureColorSpace.Srgb));

            var whiteMat = app.Assets.Create("icicle.material:lm4_white", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.9, 0.9, 0.9, 1.0),
                }));

            // Unlit luminous ceiling panel driven by baseColorFactor * baseColorTexture (pure green!).
            var unlitGreenMat = app.Assets.Create("icicle.material:lm4_unlit_green", MaterialData.Create(
                BuiltInShadingModels.Unlit,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(18.0, 18.0, 18.0, 1.0),
                    ["baseColorTexture"] = JsonValue.Create(greenTexRef),
                }));

            // Two-section mesh: Section 0 = dark non-emissive PBR, Section 1 = blue textured PBR emissive.
            const string sec0MatRef = "icicle.material:lm4_sec0_dark";
            const string sec1MatRef = "icicle.material:lm4_sec1_blue_emit";
            app.Assets.Create(sec0MatRef, MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.2, 0.05, 0.05, 1.0),
                }));
            app.Assets.Create(sec1MatRef, MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.0, 0.0, 0.0, 1.0),
                    ["emissiveFactor"] = Vec(18.0, 18.0, 18.0),
                    ["emissiveTexture"] = JsonValue.Create(blueTexRef),
                }));
            var multiMesh = app.Assets.Create(
                "icicle.mesh:lm4_multi",
                BuildTwoSectionBoxMesh(sec0MatRef, sec1MatRef, new Vector3(-1.2f, 2.0f, 0f), new Vector3(1.2f, 2.0f, 0f)));

            // Zero sun & zero sky ambient so ONLY unlit panel (green) + section 1 emissive (blue) illuminate the floor.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f)));
            app.World.Spawn(
                LightingComponents.SkyEnvironment.Init(
                    ("mode", "solid"),
                    ("zenithColor", new[] { 0f, 0f, 0f }),
                    ("horizonColor", new[] { 0f, 0f, 0f }),
                    ("groundColor", new[] { 0f, 0f, 0f }),
                    ("ambientIntensity", 0f)));

            var floor = app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, -0.1f, 0f }), ("scale", new[] { 4f, 0.2f, 4f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", whiteMat)),
                LightmapPlugin.LightmapStatic.Init(("castShadow", 1u), ("receiveLightmap", 1u)));

            // Unlit green panel (castShadow = 0) at x = -0.8, y = 2.0.
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -0.8f, 2.0f, 0f }), ("scale", new[] { 0.8f, 0.2f, 0.8f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", boxMesh), ("material", unlitGreenMat)),
                LightmapPlugin.LightmapStatic.Init(("castShadow", 0u), ("receiveLightmap", 0u)));

            // Multi-section entity using mesh's own BakedSections materials (material = 0u!).
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", multiMesh), ("material", 0u)),
                LightmapPlugin.LightmapStatic.Init(("castShadow", 1u), ("receiveLightmap", 0u)));

            var camEye = new Vector3(0f, 2.5f, 4.5f);
            var camTarget = new Vector3(0f, 0f, 0f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { camEye.X, camEye.Y, camEye.Z }),
                    ("rotation", LookAtRotationQuat(camEye, camTarget))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            app.Step(1.0 / 60.0);

            var baked = LightmapBaker.Bake(LightmapPlugin.ReadScene(app) with
            {
                Settings = new LightmapBakeSettings
                {
                    AtlasSize = 64,
                    Samples = 32,
                    Bounces = 0,
                    TexelsPerUnit = 6f,
                    ProbeSpacing = 1.5f,
                    BakeDirect = false,
                    Denoise = false,
                },
            });
            var place = baked.Allocations[floor.Raw];
            var (st, atlas) = (place.St, baked.Atlases[place.Atlas]);

            // Compute floor chart linear mean RGB (top face).
            var rx = (int)Math.Round(st.OffsetU * atlas.Size);
            var ry = (int)Math.Round(st.OffsetV * atlas.Size);
            var cs = (int)Math.Round(st.ScaleU * atlas.Size);
            var u0 = rx + (int)Math.Ceiling((1.0 / 3.0 + 0.05) * cs);
            var u1 = rx + (int)Math.Floor((2.0 / 3.0 - 0.05) * cs);
            var v0 = ry + (int)Math.Ceiling((0.5 + 0.08) * cs);
            var v1 = ry + (int)Math.Floor((1.0 - 0.08) * cs);
            double sr = 0, sg = 0, sb = 0;
            var n = 0;
            for (var y = v0; y <= v1; y++)
            {
                for (var x = u0; x <= u1; x++)
                {
                    var o = (y * atlas.Size + x) * 3;
                    sr += atlas.Linear[o];
                    sg += atlas.Linear[o + 1];
                    sb += atlas.Linear[o + 2];
                    n++;
                }
            }
            double meanR = sr / Math.Max(1, n), meanG = sg / Math.Max(1, n), meanB = sb / Math.Max(1, n);

            // Floor must receive green from icicle.unlit textured panel AND blue from Section 1 textured emissive, with ~0 red!
            Assert.True(
                meanG > 0.05 && meanB > 0.05 && meanR < 0.01,
                $"Expected floor lightmap to receive green (unlit textured) and blue (section 1 textured emissive) with ~0 red, got RGB=({meanR:F4}, {meanG:F4}, {meanB:F4}).");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public void LightmapBakerDecodesSrgbEmissiveAndAlbedoTexturesAndIsBitExactDeterministic()
    {
        var box = Primitives.CreateBox(0.5f, 0.5f, 0.5f);
        var srgbMidGreen = SolidRgbaTexture(0, 128, 0, 255, TextureColorSpace.Srgb);
        var linearMidGreen = SolidRgbaTexture(0, 128, 0, 255, TextureColorSpace.Linear);
        var srgbRedAlbedo = SolidRgbaTexture(255, 0, 0, 255, TextureColorSpace.Srgb);

        LightmapBakeResult BakeEmissiveTex(BakedTexture tex) => LightmapBaker.Bake(new LightmapBakeInput
        {
            Instances =
            [
                new LightmapBakeInstance { Id = 1, Mesh = box, World = BoxMatrix(0f, -0.1f, 0f, 3f, 0.2f, 3f), Albedo = (1f, 1f, 1f), ReceiveLightmap = true },
                new LightmapBakeInstance
                {
                    Id = 2,
                    Mesh = box,
                    World = BoxMatrix(0f, 2.0f, 0f, 0.8f, 0.1f, 0.8f),
                    SectionMaterials =
                    [
                        new LightmapBakeMaterial
                        {
                            Albedo = (0f, 0f, 0f),
                            Emissive = (20f, 20f, 20f),
                            EmissiveTexture = tex,
                        },
                    ],
                    ReceiveLightmap = false,
                },
            ],
            SkyColor = (0f, 0f, 0f),
            GroundColor = (0f, 0f, 0f),
            Settings = new LightmapBakeSettings { AtlasSize = 64, TexelsPerUnit = 6f, Samples = 16, Bounces = 0, Denoise = false },
        });

        var srgbBakeA = BakeEmissiveTex(srgbMidGreen);
        var srgbBakeB = BakeEmissiveTex(srgbMidGreen);
        var linBake = BakeEmissiveTex(linearMidGreen);

        // Bit-exact determinism across repeated textured bakes.
        Assert.Equal(srgbBakeA.Atlases[0].Linear, srgbBakeB.Atlases[0].Linear);
        Assert.Equal(srgbBakeA.Atlases[0].Rgbm, srgbBakeB.Atlases[0].Rgbm);
        Assert.Equal(srgbBakeA.Probes[0].Irradiance, srgbBakeB.Probes[0].Irradiance);

        var srgbStats = SampleBoxTopFaceStats(srgbBakeA, 1);
        var linStats = SampleBoxTopFaceStats(linBake, 1);
        Assert.True(srgbStats.MeanG > 0.02 && srgbStats.MeanR < 1e-5 && srgbStats.MeanB < 1e-5,
            $"Expected pure green textured emissive irradiance, got RGB=({srgbStats.MeanR:F5}, {srgbStats.MeanG:F5}, {srgbStats.MeanB:F5}).");
        var ratio = srgbStats.MeanG / linStats.MeanG;
        // Exact sRGB(128/255) / (128/255) = 0.21586 / 0.50196 = 0.4300.
        Assert.InRange(ratio, 0.40, 0.46);

        // Textured baseColorTexture bounce: sunlit white-factor wall with red sRGB texture bounces red light onto the floor.
        var albedoBounce = LightmapBaker.Bake(new LightmapBakeInput
        {
            Instances =
            [
                // Floor receiving indirect bounce (bakeDirect = false, so direct sun is excluded).
                new LightmapBakeInstance { Id = 1, Mesh = box, World = BoxMatrix(0f, -0.1f, 0f, 3f, 0.2f, 3f), Albedo = (0.9f, 0.9f, 0.9f), ReceiveLightmap = true },
                // Wall facing +X, lit directly by +X directional light, tinted purely red via baseColorTexture.
                new LightmapBakeInstance
                {
                    Id = 2,
                    Mesh = box,
                    World = BoxMatrix(-1.2f, 1.5f, 0f, 0.2f, 3f, 3f),
                    SectionMaterials =
                    [
                        new LightmapBakeMaterial
                        {
                            Albedo = (1f, 1f, 1f),
                            BaseColorTexture = srgbRedAlbedo,
                        },
                    ],
                    ReceiveLightmap = false,
                },
            ],
            Lights = [SceneLight.Directional(new(1f, 0.1f, 0f), new(6f))],
            SkyColor = (0f, 0f, 0f),
            GroundColor = (0f, 0f, 0f),
            Settings = new LightmapBakeSettings { AtlasSize = 64, TexelsPerUnit = 6f, Samples = 32, Bounces = 1, BakeDirect = false, Denoise = false },
        });
        var bounceStats = SampleBoxTopFaceStats(albedoBounce, 1);
        Assert.True(
            bounceStats.MeanR > 0.08 && bounceStats.MeanG < 0.005 && bounceStats.MeanB < 0.005,
            $"Expected pure red bounce from baseColorTexture wall, got RGB=({bounceStats.MeanR:F4}, {bounceStats.MeanG:F4}, {bounceStats.MeanB:F4}).");
    }

    [Fact]
    public void LightmapBakerGuardsNonFiniteUv0WithoutNanPoisoning()
    {
        var box = Primitives.CreateBox(0.5f, 0.5f, 0.5f);
        var badAttrs = (uint[])box.Attributes.Clone();
        var vCount = box.Positions.Length / 3;
        for (var v = 0; v < vCount; v++)
        {
            badAttrs[v * 3] = BitConverter.SingleToUInt32Bits((v % 3) switch
            {
                0 => float.NaN,
                1 => float.PositiveInfinity,
                _ => float.NegativeInfinity,
            });
            badAttrs[v * 3 + 1] = BitConverter.SingleToUInt32Bits((v % 2) == 0 ? float.NaN : float.PositiveInfinity);
        }
        var badUvBox = box with { Attributes = badAttrs };

        var repeatTex = SolidRgbaTexture(0, 200, 0, 255, TextureColorSpace.Linear) with
        {
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.LinearRepeat,
        };
        var clampTex = SolidRgbaTexture(0, 200, 0, 255, TextureColorSpace.Linear) with
        {
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.LinearClamp,
        };

        foreach (var tex in new[] { repeatTex, clampTex })
        {
            var result = LightmapBaker.Bake(new LightmapBakeInput
            {
                Instances =
                [
                    new LightmapBakeInstance { Id = 1, Mesh = box, World = BoxMatrix(0f, -0.1f, 0f, 3f, 0.2f, 3f), Albedo = (0.9f, 0.9f, 0.9f), ReceiveLightmap = true },
                    new LightmapBakeInstance
                    {
                        Id = 2,
                        Mesh = badUvBox,
                        World = BoxMatrix(0f, 2.0f, 0f, 1.2f, 0.1f, 1.2f),
                        SectionMaterials =
                        [
                            new LightmapBakeMaterial
                            {
                                Albedo = (0.8f, 0.8f, 0.8f),
                                BaseColorTexture = tex,
                                Emissive = (18f, 18f, 18f),
                                EmissiveTexture = tex,
                            },
                        ],
                        ReceiveLightmap = false,
                    },
                ],
                SkyColor = (0f, 0f, 0f),
                GroundColor = (0f, 0f, 0f),
                Settings = new LightmapBakeSettings { AtlasSize = 64, TexelsPerUnit = 6f, Samples = 16, Bounces = 1, Denoise = false },
            });

            Assert.All(result.Atlases[0].Linear, v => Assert.True(float.IsFinite(v), "Non-finite UV0 must not poison lightmap linear texels with NaN/Inf."));
            Assert.All(result.Probes[0].Irradiance, v => Assert.True(float.IsFinite(v), "Non-finite UV0 must not poison light probe irradiance with NaN/Inf."));

            var stats = SampleBoxTopFaceStats(result, 1);
            Assert.True(stats.MeanG > 0.05 && double.IsFinite(stats.MeanG), $"Expected clean finite green irradiance from guarded non-finite UV0, got {stats}");
        }
    }

    /// <summary>Runs entry point <c>main</c> with the inputs at bindings 0.. and the buffer it writes at the next one; returns what it wrote.</summary>
    private static async Task<byte[]> ComputeAsync(GpuSession session, string code, (uint X, uint Y) groups, int outBytes, params byte[][] inputs)
    {
        IGpuBuffer Buffer(int size, GpuBufferUsage usage) =>
            session.CreateBuffer(new GpuBufferDescriptor { Label = "compute", Size = (ulong)size, Usage = GpuBufferUsage.Storage | usage });
        var buffers = inputs.Select(i => Buffer(i.Length, GpuBufferUsage.CopyDst)).Append(Buffer(outBytes, GpuBufferUsage.CopySrc)).ToArray();
        for (var i = 0; i < inputs.Length; i++) session.Device.Queue.WriteBuffer(buffers[i], 0, inputs[i]);

        using var module = session.Device.CreateShaderModule(new GpuShaderModuleDescriptor { Label = "compute", Code = code });
        using var pipeline = await session.Device.CreateComputePipelineAsync(new GpuComputePipelineDescriptor
        {
            Label = "compute",
            Compute = new GpuProgrammableStage { Module = module, EntryPoint = "main" },
        });
        using var layout = pipeline.GetBindGroupLayout(0);
        using var group = session.Device.CreateBindGroup(new GpuBindGroupDescriptor
        {
            Label = "compute",
            Layout = layout,
            Entries = [.. buffers.Select(static (b, i) => GpuBindGroupEntry.FromBuffer((uint)i, b))],
        });
        using var encoder = session.Device.CreateCommandEncoder();
        using (var pass = encoder.BeginComputePass())
        {
            pass.SetPipeline(pipeline);
            pass.SetBindGroup(0, group);
            pass.DispatchWorkgroups(groups.X, groups.Y);
            pass.End();
        }
        using var commands = encoder.Finish();
        session.Device.Queue.Submit([commands]);
        return await session.ReadBufferAsync(buffers[^1]);
    }

    [Fact]
    public async Task AProbesSlotLeadsBackToItsPlaceOnBothSidesOfZero()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary("ddgi", new Dictionary<string, string>
        {
            ["./lib.wesl"] = DdgiBinding.DdgiCommonWesl,
            ["./main.wesl"] = """
import package::lib::{ddgi_toroidal_slot, ddgi_slot_to_grid};
@group(0) @binding(0) var<storage, read> grid: array<vec4i>;
@group(0) @binding(1) var<storage, read_write> results: array<vec4i>;
@compute @workgroup_size(1) fn main(@builtin(global_invocation_id) id: vec3u) {
  let dims = vec3i(8, 6, 8);
  let at = grid[id.x].xyz;
  let slot = ddgi_toroidal_slot(at, dims);
  results[id.x * 2u] = vec4i(slot, 0);
  results[id.x * 2u + 1u] = vec4i(ddgi_slot_to_grid(slot, at - vec3i(grid[id.x].w), dims), 0);
}
""",
        }));
        // Every place within a few grids of zero, as each of the first six probes of the grid that holds it.
        var places = Enumerable.Range(-20, 41).SelectMany(static at => Enumerable.Range(0, 6).Select(nth => (At: at, Nth: nth))).ToArray();
        var words = places.SelectMany(static p => new[] { p.At, p.At, p.At, p.Nth }).ToArray();

        var code = libraries.Link("ddgi::main", session.Tier, constants: new Dictionary<string, int> { ["ddgi_probes_group"] = 1, ["ddgi_probes_binding"] = 0 }).Code;
        var bytes = await ComputeAsync(session, code, ((uint)places.Length, 1), places.Length * 32, MemoryMarshal.AsBytes(words.AsSpan()).ToArray());

        var results = MemoryMarshal.Cast<byte, int>(bytes.AsSpan()).ToArray();
        for (var i = 0; i < places.Length; i++)
        {
            var at = places[i].At;
            var slot = results[(i * 8)..(i * 8 + 3)];
            Assert.Equal([at - 8 * (int)Math.Floor(at / 8.0), at - 6 * (int)Math.Floor(at / 6.0), at - 8 * (int)Math.Floor(at / 8.0)], slot);
            Assert.Equal([at, at, at], results[(i * 8 + 4)..(i * 8 + 7)]);
        }
    }

    /// <summary>A wall that stands where the inner grid ends has pixels on both sides of that end, as rounding has it.</summary>
    [Fact]
    public async Task TheReachOfNearbyThingsGrowsWithoutAStepWhereOneProbeGridEndsAndTheNextBegins()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        var libraries = new ShaderLibraries();
        libraries.Add(new ShaderLibrary("spacing", new Dictionary<string, string>
        {
            ["./lib.wesl"] = DdgiBinding.DdgiCommonWesl,
            ["./main.wesl"] = """
import package::lib::{DdgiUniforms, ddgi_select_cascade, ddgi_cascade_edge_blend, ddgi_spacing_at};
@group(0) @binding(0) var<storage, read> cfg: DdgiUniforms;
@group(0) @binding(1) var<storage, read> along: array<f32>;
@group(0) @binding(2) var<storage, read_write> results: array<vec2f>;
@compute @workgroup_size(1) fn main(@builtin(global_invocation_id) id: vec3u) {
  let at = vec3f(along[id.x], 0.0, 0.0);
  let cascade = ddgi_select_cascade(cfg, at);
  results[id.x] = vec2f(f32(cascade), ddgi_spacing_at(cfg, cascade, ddgi_cascade_edge_blend(cfg, cascade, at)));
}
""",
        }));
        // Two grids of 8 by 6 by 8 probes around zero, one with a probe every meter, which ends at 3, and one with a probe every 3 meters.
        var cfg = new byte[19 * 16];
        MemoryMarshal.Cast<byte, uint>(cfg.AsSpan())[0] = 2;
        new uint[] { 8, 6, 8 }.CopyTo(MemoryMarshal.Cast<byte, uint>(cfg.AsSpan())[4..]);
        MemoryMarshal.Cast<byte, float>(cfg.AsSpan())[11] = 1f;
        MemoryMarshal.Cast<byte, float>(cfg.AsSpan())[15] = 3f;
        float[] along = [0f, 1f, 2.6f, 2.9f, MathF.BitDecrement(3f), 3f, MathF.BitIncrement(3f), 3.1f, 4f];

        var code = libraries.Link("spacing::main", session.Tier, constants: new Dictionary<string, int> { ["ddgi_probes_group"] = 1, ["ddgi_probes_binding"] = 0 }).Code;
        var bytes = await ComputeAsync(session, code, ((uint)along.Length, 1), along.Length * 8, cfg, MemoryMarshal.AsBytes(along.AsSpan()).ToArray());

        var results = MemoryMarshal.Cast<byte, Vector2>(bytes.AsSpan()).ToArray();
        Assert.Equal([0f, 0f, 0f, 0f, 0f, 0f, 1f, 1f, 1f], results.Select(static r => r.X));
        var spacings = results.Select(static r => r.Y).ToArray();
        Assert.Equal((1f, 1f, 3f, 3f), (spacings[0], spacings[1], spacings[^2], spacings[^1]));
        Assert.InRange(spacings[2], 1.01f, spacings[3]);
        Assert.InRange(spacings[3], spacings[2], 2.99f);
        Assert.All(spacings[4..7], static s => Assert.Equal(3f, s, 1e-3f));
    }

    [Fact]
    public async Task ALightFallsOffTheSameInTheShaderAndInTheBake()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        SceneLight[] lights =
        [
            SceneLight.Directional(new Vector3(1f, 2f, 3f), new Vector3(1f, 2f, 3f)),
            SceneLight.Point(Vector3.Zero, new Vector3(4f, 2f, 1f), range: 6f),
            SceneLight.Spot(Vector3.Zero, -Vector3.UnitY, new Vector3(5f, 5f, 5f), range: 6f, innerAngle: 0.3f, outerAngle: 0.6f),
            SceneLight.Spot(Vector3.Zero, -Vector3.UnitY, new Vector3(5f, 5f, 5f), range: 6f, innerAngle: 0.7f, outerAngle: 0.5f),
        ];
        // At the light, near it, within and past the cone's rim, near the end of the range and past it.
        Vector3[] points =
        [
            Vector3.Zero, new(0f, -0.05f, 0f), new(0f, -0.3f, 0f), new(0.5f, -1f, 0f), new(0.45f, -1f, 0.1f),
            new(2f, -1f, 0f), new(0f, -5.9f, 0f), new(0f, -6f, 0f), new(0f, 3f, 0f),
        ];

        var libraries = new ShaderLibraries();
        libraries.Add(BuiltInShadingModels.IcicleLibrary);
        libraries.Add(new ShaderLibrary("falloff", new Dictionary<string, string>
        {
            ["./main.wesl"] = """
import icicle::light::{GpuLight, arriving};
@group(0) @binding(0) var<storage, read> lights: array<GpuLight>;
@group(0) @binding(1) var<storage, read> points: array<vec4f>;
@group(0) @binding(2) var<storage, read_write> results: array<vec4f>;
@compute @workgroup_size(1) fn main(@builtin(global_invocation_id) id: vec3u) {
  let l = arriving(lights[id.x], points[id.y].xyz);
  let at = (id.y * arrayLength(&lights) + id.x) * 2u;
  results[at] = vec4f(l.toward, l.distance);
  results[at + 1u] = vec4f(l.color, 0.0);
}
""",
        }));
        var records = new byte[lights.Length * SceneLight.RecordBytes];
        for (var i = 0; i < lights.Length; i++) lights[i].Pack(records.AsSpan(i * SceneLight.RecordBytes, SceneLight.RecordBytes), 0u);
        var pointWords = points.SelectMany(static p => new[] { p.X, p.Y, p.Z, 0f }).ToArray();
        var bytes = await ComputeAsync(
            session,
            libraries.Link("falloff::main", session.Tier).Code,
            ((uint)lights.Length, (uint)points.Length),
            lights.Length * points.Length * 32,
            records,
            MemoryMarshal.AsBytes(pointWords.AsSpan()).ToArray());
        var results = MemoryMarshal.Cast<byte, Vector4>(bytes.AsSpan()).ToArray();

        var reached = 0;
        for (var p = 0; p < points.Length; p++)
        {
            for (var i = 0; i < lights.Length; i++)
            {
                var at = (p * lights.Length + i) * 2;
                var here = lights[i].Arriving(points[p]);
                var there = new ArrivingLight(new Vector3(results[at].X, results[at].Y, results[at].Z), results[at].W, new Vector3(results[at + 1].X, results[at + 1].Y, results[at + 1].Z));
                var close = Vector3.Distance(here.Toward, there.Toward) < 1e-5f &&
                    MathF.Abs(here.Distance - there.Distance) <= 1e-5f * MathF.Max(1f, here.Distance) &&
                    Vector3.Distance(here.Color, there.Color) <= 2e-3f * here.Color.Length();
                Assert.True(close, $"Light {i} at {points[p]}: {here} in C#, {there} in the shader.");
                if (here.Any) reached++;
            }
        }
        Assert.InRange(reached, 15, lights.Length * points.Length - 5);
        // One metre from a light of intensity 4 and a long range: 4 / (1 + 0.01), not the plain inverse square.
        Assert.Equal(3.9603961f, SceneLight.Point(Vector3.Zero, new Vector3(4f), range: 1000f).Arriving(Vector3.UnitX).Color.X, 5);
    }

    [Fact]
    public async Task TheBakeAndTheScreenReadTheSameMaterials()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(Plugins: [RenderPlugins.Default], Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        MaterialData Pbr(double r, AlphaMode alpha = AlphaMode.Opaque) => MaterialData.Create(
            BuiltInShadingModels.Pbr,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = Vec(r, 0.5, 0.25, 1.0), ["emissiveFactor"] = Vec(0.0, r, 0.0) },
            new RenderState { AlphaMode = alpha });
        const string firstRef = "icicle.material:parity_first";
        const string secondRef = "icicle.material:parity_second";
        var first = app.Assets.Create(firstRef, Pbr(0.1));
        app.Assets.Create(secondRef, Pbr(0.2, AlphaMode.Blend));
        var glow = app.Assets.Create("icicle.material:parity_glow", MaterialData.Create(BuiltInShadingModels.Unlit));
        var toon = app.Assets.Create("icicle.material:parity_toon", MaterialData.Create(
            BuiltInShadingModels.Toon,
            new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = Vec(1.0, 0.0, 0.0, 1.0), ["shadeColorFactor"] = Vec(0.0, 0.0, 1.0, 1.0) }));
        var broken = app.Assets.Load("icicle.material:parity_missing");
        var mesh = app.Assets.Create("icicle.mesh:parity", BuildTwoSectionBoxMesh(firstRef, secondRef, Vector3.Zero, Vector3.UnitY));
        var bare = app.Assets.Create("icicle.mesh:parity_bare", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
        Entity Spawn(uint meshHandle, uint material, uint from = 0, uint to = 0) => app.World.Spawn(
            MeshRendererComponents.MeshRenderer.Init(("mesh", meshHandle), ("material", material)),
            MeshRendererComponents.MaterialOverrides.Init(("from", new uint[] { from, 0, 0, 0, 0, 0, 0, 0 }), ("to", new uint[] { to, 0, 0, 0, 0, 0, 0, 0 })),
            LightmapPlugin.LightmapStatic.Init());
        Entity[] spawned =
        [
            Spawn(mesh, 0), Spawn(mesh, toon), Spawn(mesh, 0, first, glow), Spawn(mesh, 0, first, broken), Spawn(mesh, glow, glow, toon),
            Spawn(bare, 0), Spawn(bare, 0, 0, toon), Spawn(bare, broken),
        ];
        for (var i = 0; i < 3; i++) app.Step(1.0 / 60.0);

        var pool = app.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!.Instances;
        var table = app.World.GetObjectResource<ForwardPlusRenderer>(ForwardPlusPlugin.Resource)!.Materials.GiMaterials.Pack();
        var baked = LightmapPlugin.ReadScene(app).Instances.ToDictionary(static i => i.Id);
        foreach (var e in spawned)
        {
            var slots = pool.SlotsOf(e.Raw);
            Assert.Equal(slots is { Count: > 0 }, baked.ContainsKey(e.Raw));
            if (slots is not { Count: > 0 } drawn) continue;
            var materials = baked[e.Raw].SectionMaterials!;
            Assert.Equal(drawn.Count, materials.Count);
            for (var s = 0; s < drawn.Count; s++)
            {
                var slot = (int)pool.Words[(drawn.First + s) * InstancePool.RecordWords + 18];
                var record = table.AsSpan(slot * GiMaterialTable.RecordWords, GiMaterialTable.RecordWords);
                var floats = MemoryMarshal.Cast<uint, float>(record);
                Assert.Equal((floats[0], floats[1], floats[2]), materials[s].Albedo);
                Assert.Equal((floats[4], floats[5], floats[6]), materials[s].Emissive);
                Assert.Equal((record[7] & 2u) != 0u, materials[s].Transparent);
            }
        }
        Assert.Equal(5, baked.Count);
        // Toon mixes 0.7 of its base with 0.3 of its shade.
        Assert.Equal((0.7f, 0f, 0.3f), baked[spawned[1].Raw].SectionMaterials![0].Albedo);
    }
}
