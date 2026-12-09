using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.Render.VisibilityBuffer;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class Bc5NormalGpuTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-bc5-normal";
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

    private static BakedTexture MakeSolidNormalBakedTexture(int size, GpuTextureFormat format, byte r, byte g, byte b)
    {
        var levels = new List<byte[]>();
        for (var s = size; s >= 1; s >>= 1)
        {
            var rgba = new byte[s * s * 4];
            for (var i = 0; i < rgba.Length; i += 4)
            {
                rgba[i] = r;
                rgba[i + 1] = g;
                rgba[i + 2] = b;
                rgba[i + 3] = 255;
            }
            levels.Add(format.IsCompressed() ? BlockTextureCodec.Encode(rgba, s, s, format) : rgba);
        }

        // Round-trip through BakedTextureCodec to exercise the exact runtime decode path.
        var encoded = BakedTextureCodec.Encode(new BakedTexture
        {
            ColorSpace = TextureColorSpace.Linear,
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.LinearRepeat,
            SourceSize = (size, size),
            Width = size,
            Height = size,
            Levels = levels,
            Format = format,
        });
        return BakedTextureCodec.Decode(encoded);
    }

    private static BakedTexture MakeFlatNormalBakedTexture(int size, GpuTextureFormat format) =>
        MakeSolidNormalBakedTexture(size, format, 128, 128, 255);

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId)]
    [InlineData(VisibilityBufferRenderer.PathId)]
    public async Task FrontLitQuadWithFlatBc5NormalMapRendersBrightlyLitNotInvertedBlack(string pathId)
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

            var quadMesh = app.Assets.Create("icicle.mesh:bc5_quad", BakedMesh.FromMeshData(Primitives.CreateQuad(2f, 2f)));
            app.Assets.Create("icicle.texture:bc5_normal_256", MakeFlatNormalBakedTexture(256, GpuTextureFormat.Bc5RgUnorm));
            app.Assets.Create("icicle.texture:bc5_normal_512", MakeFlatNormalBakedTexture(512, GpuTextureFormat.Bc5RgUnorm));
            app.Assets.Create("icicle.texture:rgba_normal_256", MakeFlatNormalBakedTexture(256, GpuTextureFormat.Rgba8Unorm));

            uint MakeNormalMaterial(string name, string normalRef) => app.Assets.Create(
                $"icicle.material:{name}",
                MaterialData.Create(
                    BuiltInShadingModels.Pbr,
                    new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                    {
                        ["baseColorFactor"] = Vec(1.0, 1.0, 1.0, 1.0),
                        ["metallicFactor"] = JsonValue.Create(0.0),
                        ["roughnessFactor"] = JsonValue.Create(1.0),
                        ["normalTexture"] = JsonValue.Create(normalRef),
                        ["normalTextureScale"] = JsonValue.Create(1.0),
                    }));

            var bc5Mat256 = MakeNormalMaterial("bc5_256", "icicle.texture:bc5_normal_256");
            var bc5Mat512 = MakeNormalMaterial("bc5_512", "icicle.texture:bc5_normal_512");
            var rgbaMat256 = MakeNormalMaterial("rgba_256", "icicle.texture:rgba_normal_256");

            // Strong front directional light (+Z toward light); zero ambient sky so ONLY direct NdotL lights the quad.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("color", new[] { 1f, 1f, 1f }), ("intensity", 4f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "reinhard"), ("exposure", 0f)));

            var quadEnt = app.World.Spawn(
                CoreComponents.Transform.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", rgbaMat256)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 2.5f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var renderer = Renderer.Of(app);
            var device = renderer.Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            async Task<(byte R, byte G, byte B)> RenderCenterWithMaterial(uint matHandle, string tag)
            {
                app.World.Insert(quadEnt, MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", matHandle)));
                app.Step(1.0 / 60.0);
                var shot = $"bc5_{pathId}_{tag}.png";
                await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = shot });
                return PixelAt(host.Images[shot], 32, 32);
            }

            var refPx = await RenderCenterWithMaterial(rgbaMat256, "rgba256");
            var bc5Px256 = await RenderCenterWithMaterial(bc5Mat256, "bc5_256");
            var bc5Px512 = await RenderCenterWithMaterial(bc5Mat512, "bc5_512");

            Assert.True(refPx.R > 150 && refPx.G > 150 && refPx.B > 150,
                $"[{pathId}] Reference 3-channel normal quad should be brightly lit, got {refPx}");
            Assert.True(bc5Px256.R > 150 && bc5Px256.G > 150 && bc5Px256.B > 150,
                $"[{pathId}] 256x256 BC5 normal quad must reconstruct +Z and render brightly lit (not inverted black), got {bc5Px256} (ref={refPx})");
            Assert.True(bc5Px512.R > 150 && bc5Px512.G > 150 && bc5Px512.B > 150,
                $"[{pathId}] 512x512 BC5->BC7 normal quad must reconstruct +Z and render brightly lit (not inverted black), got {bc5Px512} (ref={refPx})");
            Assert.InRange(Math.Abs(bc5Px256.R - refPx.R), 0, 8);
            Assert.InRange(Math.Abs(bc5Px512.R - refPx.R), 0, 8);

            var gpuErr = await device.PopErrorScopeAsync();
            Assert.Null(gpuErr);
            foreach (var (key, pipe) in renderer.Session.Pipelines.Entries())
            {
                Assert.True(
                    pipe.Status != PipelineStatus.Failed,
                    $"Pipeline {key} failed: {string.Join("; ", pipe.Diagnostics.Select(d => d.Message))}");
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
    public async Task BlackBc5NormalWithZeroScaleResolvesToGeometricNormalWithoutNaN(string pathId)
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

            var quadMesh = app.Assets.Create("icicle.mesh:bc5_black_quad", BakedMesh.FromMeshData(Primitives.CreateQuad(2f, 2f)));
            app.Assets.Create("icicle.texture:bc5_black_256", MakeSolidNormalBakedTexture(256, GpuTextureFormat.Bc5RgUnorm, 0, 0, 0));
            app.Assets.Create("icicle.texture:bc5_black_512", MakeSolidNormalBakedTexture(512, GpuTextureFormat.Bc5RgUnorm, 0, 0, 0));
            app.Assets.Create("icicle.texture:rgba_flat_256", MakeFlatNormalBakedTexture(256, GpuTextureFormat.Rgba8Unorm));

            uint MakeNormalMaterial(string name, string normalRef, double scale) => app.Assets.Create(
                $"icicle.material:{name}",
                MaterialData.Create(
                    BuiltInShadingModels.Pbr,
                    new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                    {
                        ["baseColorFactor"] = Vec(1.0, 1.0, 1.0, 1.0),
                        ["metallicFactor"] = JsonValue.Create(0.0),
                        ["roughnessFactor"] = JsonValue.Create(1.0),
                        ["normalTexture"] = JsonValue.Create(normalRef),
                        ["normalTextureScale"] = JsonValue.Create(scale),
                    }));

            var refMat = MakeNormalMaterial("rgba_flat_ref", "icicle.texture:rgba_flat_256", 1.0);
            var black256Mat = MakeNormalMaterial("bc5_black_256_zero", "icicle.texture:bc5_black_256", 0.0);
            var black512Mat = MakeNormalMaterial("bc5_black_512_zero", "icicle.texture:bc5_black_512", 0.0);

            var lightEnt = app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("color", new[] { 1f, 1f, 1f }), ("intensity", 4f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.SkyEnvironment.Init(
                ("mode", "solid"),
                ("horizonColor", new[] { 0f, 0f, 0f }),
                ("ambientIntensity", 0f)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "reinhard"), ("exposure", 0f)));

            var quadEnt = app.World.Spawn(
                CoreComponents.Transform.Init(),
                MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", refMat)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 2.5f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 100f)),
                CameraComponents.Camera.Init(("path", pathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var renderer = Renderer.Of(app);
            var device = renderer.Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);

            async Task<(byte R, byte G, byte B)> RenderCenterWithMaterial(uint matHandle, string tag)
            {
                app.World.Insert(quadEnt, MeshRendererComponents.MeshRenderer.Init(("mesh", quadMesh), ("material", matHandle)));
                app.Step(1.0 / 60.0);
                var shot = $"bc5_zero_{pathId}_{tag}.png";
                await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = shot });
                return PixelAt(host.Images[shot], 32, 32);
            }

            // Front-lit (+Z): geometric normal +Z must be brightly lit and match reference.
            var refFrontPx = await RenderCenterWithMaterial(refMat, "front_ref");
            var black256FrontPx = await RenderCenterWithMaterial(black256Mat, "front_black256");
            var black512FrontPx = await RenderCenterWithMaterial(black512Mat, "front_black512");

            Assert.True(refFrontPx.R > 150 && refFrontPx.G > 150 && refFrontPx.B > 150,
                $"[{pathId}] Reference front-lit quad should be brightly lit, got {refFrontPx}");
            Assert.True(black256FrontPx.R > 150 && black256FrontPx.G > 150 && black256FrontPx.B > 150,
                $"[{pathId}] 256x256 black BC5 normal with scale=0 must resolve to finite geometric normal, got {black256FrontPx} (ref={refFrontPx})");
            Assert.True(black512FrontPx.R > 150 && black512FrontPx.G > 150 && black512FrontPx.B > 150,
                $"[{pathId}] 512x512 black BC5 normal with scale=0 must resolve to finite geometric normal, got {black512FrontPx} (ref={refFrontPx})");
            Assert.InRange(Math.Abs(black256FrontPx.R - refFrontPx.R), 0, 8);
            Assert.InRange(Math.Abs(black512FrontPx.R - refFrontPx.R), 0, 8);

            // Back-lit (-Z): geometric normal +Z has NdotL = -1 and must stay dark (a NaN normal bypasses ndl <= 0 and produces min(NaN, 1) = 1!).
            app.World.Insert(lightEnt, CoreComponents.Transform.Init(("rotation", new[] { 0f, 1f, 0f, 0f })));
            var refBackPx = await RenderCenterWithMaterial(refMat, "back_ref");
            var black256BackPx = await RenderCenterWithMaterial(black256Mat, "back_black256");
            var black512BackPx = await RenderCenterWithMaterial(black512Mat, "back_black512");

            Assert.Equal((0, 0, 0), refBackPx);
            Assert.Equal((0, 0, 0), black256BackPx);
            Assert.Equal((0, 0, 0), black512BackPx);

            var gpuErr = await device.PopErrorScopeAsync();
            Assert.Null(gpuErr);
            foreach (var (key, pipe) in renderer.Session.Pipelines.Entries())
            {
                Assert.True(
                    pipe.Status != PipelineStatus.Failed,
                    $"Pipeline {key} failed: {string.Join("; ", pipe.Diagnostics.Select(d => d.Message))}");
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
