using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;
using Icicle.Render.Deferred;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class StreamedVirtualGeometryGpuTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-streamed-vg";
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

    private sealed class BakedChunkSource(string id, Dictionary<string, byte[]> chunks) : IAssetSource
    {
        private int _reads;
        public volatile bool AllowReads = true;
        public int ReadCount => Volatile.Read(ref _reads);
        public string Id { get; } = id;
        public string Prefix => "";
        public bool IsBaked => true;

        public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default) =>
            throw new FileNotFoundException(relativePath);

        public Task<byte[]?> ReadChunkAsync(string relativePath, CancellationToken cancellationToken = default)
        {
            if (!AllowReads) return Task.FromResult<byte[]?>(null);
            if (!chunks.TryGetValue(relativePath, out var bytes))
                return Task.FromResult<byte[]?>(null);
            Interlocked.Increment(ref _reads);
            return Task.FromResult<byte[]?>(bytes);
        }
    }

    private sealed class RedrawSignal : IRedrawRequest
    {
        private readonly SemaphoreSlim _asked = new(0);
        public void Request() => _asked.Release();
        public Task<bool> AskedAsync() => _asked.WaitAsync(TimeSpan.FromSeconds(30));
    }

    // Steps like an on-demand Driver, when the render side asks for a frame, until page feedback has streamed Page 1 in beside the pinned root.
    private static async Task StepUntilPage1IsMountedAsync(App app)
    {
        var redraw = new RedrawSignal();
        app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, redraw);
        var streamer = app.World.GetObjectResource<AssetResidency>(AssetResidency.Resource)!.Streamer;
        app.Step(1.0 / 60.0);
        while (streamer.Stats().Pages.Resident < 2)
        {
            Assert.True(await redraw.AskedAsync(), "The render side asked for no frame before Page 1 was mounted.");
            app.Step(1.0 / 60.0);
        }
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

    private static double RegionMeanLuma(RgbaImage img, int x0, int y0, int x1, int y1)
    {
        var (r, g, b) = RegionMeanRgb(img, x0, y0, x1, y1);
        return 0.2126 * r + 0.7152 * g + 0.0722 * b;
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

    private static MeshData OffsetQuad(float width, float height, float dx)
    {
        var q = Primitives.CreateQuad(width, height);
        var pos = (float[])q.Positions.Clone();
        for (var i = 0; i < pos.Length; i += 3) pos[i] += dx;
        var cb = (float[])q.ClusterBounds.Clone();
        cb[0] += dx;
        return q with
        {
            Positions = pos,
            ClusterBounds = cb,
            Bounds = [q.Bounds[0] + dx, q.Bounds[1], q.Bounds[2], q.Bounds[3] + dx, q.Bounds[4], q.Bounds[5]],
        };
    }

    private static void WriteLod(
        Span<uint> dst,
        int clusterIdx,
        Vector3 lodCenter,
        float lodRadius,
        Vector3 parentCenter,
        float parentRadius,
        float lodError,
        float parentError,
        uint packedMeta,
        uint localPage,
        uint childPage)
    {
        var o = clusterIdx * 12;
        var f = MemoryMarshal.Cast<uint, float>(dst);
        f[o + 0] = lodCenter.X;
        f[o + 1] = lodCenter.Y;
        f[o + 2] = lodCenter.Z;
        f[o + 3] = lodRadius;
        f[o + 4] = parentCenter.X;
        f[o + 5] = parentCenter.Y;
        f[o + 6] = parentCenter.Z;
        f[o + 7] = parentRadius;
        f[o + 8] = lodError;
        f[o + 9] = parentError;
        dst[o + 10] = packedMeta;
        dst[o + 11] = (localPage & 0xffffu) | ((childPage & 0xffffu) << 16);
    }

    /// <summary>
    /// Builds a 2-page, 3-cluster streamed quad:
    /// Cluster 0 (Page 0 root, LOD 1) covers the coarse inner body (x in [-1,+1]);
    /// Clusters 1 and 2 (Page 1 leaves, LOD 0) cover refined left ([-2.2,0]) and right ([0,+2.2]) halves.
    /// </summary>
    private static (BakedMesh Mesh, byte[] Page1Bytes) BuildTwoPageStreamedQuad(string chunkId)
    {
        var root = Primitives.CreateQuad(2.0f, 4f);
        var left = OffsetQuad(2.2f, 4f, -1.1f);
        var right = OffsetQuad(2.2f, 4f, +1.1f);

        var clusters = new uint[12];
        root.Clusters.AsSpan(0, 4).CopyTo(clusters.AsSpan(0, 4));
        // Clusters 1 and 2 are placeholders overwritten when Page 1 mounts.
        clusters[4] = 0u; clusters[5] = 0u; clusters[6] = 4u; clusters[7] = 2u;
        clusters[8] = 0u; clusters[9] = 0u; clusters[10] = 4u; clusters[11] = 2u;

        var clusterBounds = new float[24];
        root.ClusterBounds.AsSpan(0, 8).CopyTo(clusterBounds.AsSpan(0, 8));
        left.ClusterBounds.AsSpan(0, 8).CopyTo(clusterBounds.AsSpan(8, 8));
        right.ClusterBounds.AsSpan(0, 8).CopyTo(clusterBounds.AsSpan(16, 8));

        var clusterLod = new uint[36];
        WriteLod(clusterLod, 0, Vector3.Zero, 3.2f, Vector3.Zero, 3.2f, lodError: 5.0f, parentError: -1.0f, packedMeta: 0x201u, localPage: 0u, childPage: 1u);
        WriteLod(clusterLod, 1, new(-1.1f, 0f, 0f), 2.5f, Vector3.Zero, 3.2f, lodError: 0.0f, parentError: 5.0f, packedMeta: 0x100u, localPage: 1u, childPage: 0xffffu);
        WriteLod(clusterLod, 2, new(+1.1f, 0f, 0f), 2.5f, Vector3.Zero, 3.2f, lodError: 0.0f, parentError: 5.0f, packedMeta: 0x100u, localPage: 1u, childPage: 0xffffu);

        var page1 = new BakedMeshPage
        {
            Positions = [.. left.Positions, .. right.Positions],
            Normals = [.. left.Normals, .. right.Normals],
            Attributes = [.. left.Attributes, .. right.Attributes],
            Uv1 = [.. left.Uv1!, .. right.Uv1!],
            ClusterVertices = [0u, 1u, 2u, 3u, 4u, 5u, 6u, 7u],
            ClusterTriangles = [.. left.ClusterTriangles, .. right.ClusterTriangles],
            ClusterOffsets = [0u, 0u, 4u, 2u, 4u, 6u, 4u, 2u],
        };

        var mesh = new BakedMesh
        {
            Bounds = [-2.2f, -2f, -0.01f, 2.2f, 2f, 0.01f],
            Sections = [new MeshSection(0, ClusterCount: 3, LeafClusterCount: 2)],
            BakedSections = [new BakedMeshSection("", 0, 3, 2)],
            Clusters = clusters,
            ClusterBounds = clusterBounds,
            ClusterLod = clusterLod,
            ClusterVertices = root.ClusterVertices,
            ClusterTriangles = root.ClusterTriangles,
            Positions = root.Positions,
            Normals = root.Normals,
            Attributes = root.Attributes,
            Uv1 = root.Uv1,
            Streaming = new BakedMeshStreaming(
            [
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 0, ClusterCount = 1, VertexCount = 4, Deps = [], ChunkId = "" },
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 1, ClusterCount = 2, VertexCount = 8, Deps = [0], ChunkId = chunkId },
            ]),
        };

        return (mesh, BakedMeshCodec.EncodePage(page1));
    }

    [Fact]
    public async Task StreamedTranslucentMesh_TriggersPageFeedback_AndRendersSingleResidentCutWithoutDoubleBlendOrMissingLeaves()
    {
        var (streamedMesh, page1Bytes) = BuildTwoPageStreamedQuad("page1");
        var chunkSource = new BakedChunkSource(
            "test.streamedChunks",
            new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["streamed_quad.mesh#page1"] = page1Bytes,
            });
        var chunkPlugin = new PluginDefinition("test.streamedChunksPlugin", register: [chunkSource]);

        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, chunkPlugin, RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            const int size = 64;
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = size, ["height"] = size });

            const string Red = "icicle.material:vg_red_blend";
            var redBlendMat = app.Assets.Create(Red, RedGlass);
            var meshHandle = app.Assets.Create("icicle.mesh:streamed_quad.mesh", streamedMesh with { BakedSections = [new BakedMeshSection(Red, 0, 3, 2)] });

            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("intensity", 0f), ("castShadows", 0u)));
            app.World.Spawn(LightingComponents.PostProcess.Init(("tonemap", "none"), ("exposure", 0f)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", meshHandle), ("material", redBlendMat)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 4.5f })),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            await StepUntilPage1IsMountedAsync(app);

            Assert.True(chunkSource.ReadCount >= 1,
                "Expected ClusterCull page feedback to stream Page 1 for a translucent-only Virtual Geometry mesh.");

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "vg_translucent.png" });
            var img = host.Images["vg_translucent.png"];
            // Center overlaps root + leaves (detects double-blend overdraw); left & right wings are covered ONLY by Page 1 leaves 1 & 2.
            var centerRgb = RegionMeanRgb(img, 28, 24, 36, 40);
            var leftWingRgb = RegionMeanRgb(img, 12, 24, 18, 40);
            var rightWingRgb = RegionMeanRgb(img, 46, 24, 52, 40);

            // Linear 0.51 premultiplied over black -> sRGB(0.51) * 255 = 189; double-blended (0.76) = 226; missing leaf = 0.
            Assert.InRange(centerRgb.R, 170.0, 202.0);
            Assert.InRange(leftWingRgb.R, 170.0, 202.0);
            Assert.InRange(rightWingRgb.R, 170.0, 202.0);

            var thumbnail = await ThumbnailAsync(app, "icicle.mesh:streamed_quad.mesh");
            byte[] At(int x) => thumbnail[((32 * 64 + x) * 4)..((32 * 64 + x + 1) * 4)];
            Assert.Equal(new byte[] { 255, 0, 0, 130 }, At(32));
            Assert.Equal(At(32), At(19));
            Assert.Equal(At(32), At(45));

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error: {err?.Message}");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    // An alpha of 0.5 lies between two bytes and is rounded to either.
    private static MaterialData RedGlass => MaterialData.Create(
        BuiltInShadingModels.Unlit,
        new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = Vec(1.0, 0.0, 0.0, 0.51) },
        new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true });

    private static async Task<byte[]> ThumbnailAsync(App app, string mesh)
    {
        var drawn = await CallRpcAsync(app, "render.thumbnail", new JsonObject { ["ref"] = mesh, ["size"] = 64, ["file"] = false, ["inline"] = "preview" });
        return PngCodec.Decode(Convert.FromBase64String(drawn!["preview"]!["base64"]!.GetValue<string>())).Pixels;
    }

    /// <summary>Glass with levels of detail would look denser with every level that is blended over the others.</summary>
    [Fact]
    public async Task AThumbnailBlendsOnlyTheFinestLevelOfAMesh()
    {
        const string Glass = "icicle.material:glass";
        var pane = BakedMesh.FromMeshData(Primitives.CreateQuad(2f, 2f), Glass);
        var lod = new uint[24];
        WriteLod(lod, 0, Vector3.Zero, 1.5f, Vector3.Zero, 1.5f, lodError: 0f, parentError: 5f, packedMeta: 0x100u, localPage: 0u, childPage: 0xffffu);
        WriteLod(lod, 1, Vector3.Zero, 1.5f, Vector3.Zero, 1.5f, lodError: 5f, parentError: -1f, packedMeta: 0x201u, localPage: 0u, childPage: 0xffffu);
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, RenderPlugins.Default], Host: new TestGpuHost(gpu)));
        await app.StartAsync();
        app.Assets.Create(Glass, RedGlass);
        app.Assets.Create("icicle.mesh:pane", pane);
        app.Assets.Create("icicle.mesh:levels", pane with
        {
            Sections = [new MeshSection(0, ClusterCount: 2, LeafClusterCount: 1)],
            BakedSections = [new BakedMeshSection(Glass, 0, 2, 1)],
            Clusters = [.. pane.Clusters, .. pane.Clusters],
            ClusterBounds = [.. pane.ClusterBounds, .. pane.ClusterBounds],
            ClusterLod = lod,
        });
        app.Step(1.0 / 60.0);
        Assert.Equal(await ThumbnailAsync(app, "icicle.mesh:pane"), await ThumbnailAsync(app, "icicle.mesh:levels"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StreamedOpaqueMesh_CastsCompleteShadow_AfterPage1Mounts(bool sunPages)
    {
        var (streamedMesh, page1Bytes) = BuildTwoPageStreamedQuad("page1");
        var chunkSource = new BakedChunkSource(
            "test.streamedShadowChunks",
            new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["streamed_blocker.mesh#page1"] = page1Bytes,
            })
        {
            AllowReads = false,
        };
        var chunkPlugin = new PluginDefinition("test.streamedShadowChunksPlugin", register: [chunkSource]);

        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, chunkPlugin, RenderPlugins.Default],
            Host: host));
        await app.StartAsync();
        try
        {
            const int size = 64;
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = size, ["height"] = size });

            var floorMesh = app.Assets.Create("icicle.mesh:vg_sh_floor", BakedMesh.FromMeshData(Primitives.CreateBox(16f, 0.1f, 16f)));
            var blockerHandle = app.Assets.Create("icicle.mesh:streamed_blocker.mesh", streamedMesh);
            var whiteMat = app.Assets.Create("icicle.material:vg_sh_white", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = Vec(0.9, 0.9, 0.9, 1.0),
                    ["metallicFactor"] = JsonValue.Create(0.0),
                    ["roughnessFactor"] = JsonValue.Create(0.95),
                },
                new RenderState { DoubleSided = true }));

            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, -0.1f, 0f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", floorMesh), ("material", whiteMat)));

            // Place the streamed quad horizontally at y = 3.0 (rotated -90 deg around X) below the SpotLight at y = 6.0.
            // Page 0 root ([-1,+1]) shadows x in [-2,+2]; Page 1 leaves ([-2.2,+2.2]) shadow x in [-4.4,+4.4], z in [-4,+4].
            // Below the sun, which shines straight down, a quad twice as large does.
            var flatRot = Quaternion.CreateFromAxisAngle(Vector3.UnitX, -MathF.PI * 0.5f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { 0f, 3.0f, 0f }),
                    ("rotation", new[] { flatRot.X, flatRot.Y, flatRot.Z, flatRot.W }),
                    ("scale", sunPages ? new[] { 2f, 2f, 2f } : new[] { 1f, 1f, 1f })),
                MeshRendererComponents.MeshRenderer.Init(("mesh", blockerHandle), ("material", whiteMat)));

            app.World.Spawn(
                CoreComponents.Transform.Init(("rotation", new[] { flatRot.X, flatRot.Y, flatRot.Z, flatRot.W })),
                LightingComponents.DirectionalLight.Init(
                    ("intensity", sunPages ? 2f : 0f), ("castShadows", sunPages ? 1u : 0u), ("virtualShadows", sunPages ? 1u : 0u)));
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
                    ("intensity", sunPages ? 0f : 180f),
                    ("range", 25f),
                    ("innerAngle", 0.9f),
                    ("outerAngle", 1.15f),
                    ("castShadows", sunPages ? 0u : 1u)));

            // Camera below y=3 looking at (0,0,0) sees x in [-5.3, +5.3] across y=32 on the floor.
            var camEye = new Vector3(0f, 2.2f, 9.0f);
            var camTarget = new Vector3(0f, 0f, 0f);
            app.World.Spawn(
                CoreComponents.Transform.Init(
                    ("translation", new[] { camEye.X, camEye.Y, camEye.Z }),
                    ("rotation", LookAtRotationQuat(camEye, camTarget))),
                CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 3f), ("near", 0.1f), ("far", 50f)),
                CameraComponents.Camera.Init(("path", sunPages ? DeferredRenderer.PathId : ForwardPlusRenderer.PathId), ("clearColor", new[] { 0f, 0f, 0f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);

            // Allow Page 1 to stream in and mount (so left=Cluster 1 and right=Cluster 2 are the resident cut).
            chunkSource.AllowReads = true;
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            await StepUntilPage1IsMountedAsync(app);
            Assert.True(chunkSource.ReadCount >= 1, "Expected Page 1 to stream in for the opaque blocker.");

            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "vg_shadow_mounted.png" });
            var img = host.Images["vg_shadow_mounted.png"];
            // At y=32..36 (z ≈ 0), half-width ≈ 5.3m:
            // x=14..18 maps to world x ≈ -3.0..-2.3 (covered ONLY by Page 1 Cluster 1),
            // x=46..50 maps to world x ≈ +2.3..+3.0 (covered ONLY by Page 1 tail Cluster 2),
            // x=1..3 maps to world x ≈ -5.0 (outside blocker shadow [-4.4, +4.4], directly lit).
            var leftWingShadow = RegionMeanLuma(img, 14, 32, 18, 36);
            var rightWingShadow = RegionMeanLuma(img, 46, 32, 50, 36);
            var outerLit = RegionMeanLuma(img, 1, 32, 3, 36);
            Assert.True(outerLit > 30.0, $"Expected unoccluded outer floor to be lit, got {outerLit:F1}.");
            Assert.True(leftWingShadow < 15.0, $"Expected left wing under streamed Cluster 1 to be shadowed, got {leftWingShadow:F1}.");
            Assert.True(rightWingShadow < 15.0, $"Expected right wing under streamed tail Cluster 2 to be shadowed, got {rightWingShadow:F1}.");

            var err = await device.PopErrorScopeAsync();
            Assert.True(err is null, $"WebGPU validation error: {err?.Message}");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }
}
