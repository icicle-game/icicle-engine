using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.Particles;
using Icicle.Render.Pools;
using Icicle.Render.Shaders;
using Icicle.Render.Upscale;
using Icicle.Render.VisibilityBuffer;

namespace Icicle.Render.Tests;

public sealed class AdvancedRenderUnitTests
{
    private sealed class FakePageStore(int maxVertices) : IGeometryPageStore
    {
        private readonly HashSet<int> _mounted = [];
        private int _usedVertices;
        private int _nextVertex;

        public ulong? Budget { get; } = (ulong)(maxVertices * 64);
        public IReadOnlySet<int> Mounted => _mounted;
        public List<int> UnmountedOrder { get; } = [];
        public List<int> ReleasedVertices { get; } = [];

        public GeometryPoolStats Stats()
        {
            var free = Math.Max(0, maxVertices - _usedVertices);
            return new GeometryPoolStats(
                new GeometryPoolByteStats((ulong)(_usedVertices * 64), (ulong)(maxVertices * 64), Budget),
                new Dictionary<string, GeometryStreamStats>(StringComparer.Ordinal)
                {
                    ["vertices"] = new(_usedVertices, maxVertices, free),
                    ["staticVertices"] = new(_usedVertices, maxVertices, free),
                    ["slots"] = new(0, 1024, 1024),
                    ["triangleWords"] = new(0, 1024, 1024),
                },
                new GeometryRegionStats(0, 0, 0));
        }

        public bool WouldFitPage(BakedMeshPage page) => _usedVertices + page.Positions.Length / 3 <= maxVertices;

        public GeometryPageAllocation MountPage(GeometryMesh mesh, int localPage, BakedMeshPage page)
        {
            var vc = page.Positions.Length / 3;
            if (!WouldFitPage(page)) throw new ArgumentOutOfRangeException(nameof(page));
            _mounted.Add(localPage);
            _usedVertices += vc;
            var start = _nextVertex;
            _nextVertex += vc;
            return new GeometryPageAllocation(start, start, 0, 0, vc, page.ClusterVertices.Length, (page.ClusterTriangles.Length + 3) / 4, vc * 64);
        }

        public void UnmountPage(GeometryMesh mesh, int localPage)
        {
            _mounted.Remove(localPage);
            UnmountedOrder.Add(localPage);
        }

        public void ReleasePage(GeometryPageAllocation alloc)
        {
            _usedVertices -= alloc.VertexCount;
            ReleasedVertices.Add(alloc.VertexCount);
        }
    }

    private static BakedMeshPage MakePage(int vertexCount) => new()
    {
        Positions = new float[vertexCount * 3],
        Normals = new float[vertexCount * 7],
        Attributes = new uint[vertexCount * 3],
        ClusterVertices = [0u, 1u, 2u],
        ClusterTriangles = [0, 1, 2, 0],
        ClusterOffsets = [0u, 0u],
    };

    [Fact]
    public void BarycentricsLibraryLinksDivisionFreeEdgeFunction()
    {
        var libs = new ShaderLibraries();
        libs.Add(Barycentrics.Library);
        var linked = libs.Link("icicle_barycentrics", CapabilityTier.T1, new HashSet<string>());
        Assert.Contains("calc_bary_deriv", linked.Code, StringComparison.Ordinal);
        Assert.Contains("front_facing", linked.Code, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GeometryStreamerKeepsPage0PinnedAndEvictsLeavesBottomUpLru()
    {
        // Budget fits Page 1 (10v) + Page 2 (10v) = 20v, NOT Page 3 (10v) simultaneously.
        // DAG: Page 0 (pinned root) -> Page 1 -> Page 2 (leaf), and Page 0 -> Page 3 (leaf).
        var store = new FakePageStore(maxVertices: 20);
        var chunks = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["p1"] = BakedMeshCodec.EncodePage(MakePage(10)),
            ["p2"] = BakedMeshCodec.EncodePage(MakePage(10)),
            ["p3"] = BakedMeshCodec.EncodePage(MakePage(10)),
        };
        var gpuDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var rangeReady = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var streamer = new GeometryStreamer(
            session: null,
            store,
            (_, chunkId) => Task.FromResult(chunks[chunkId]),
            maxConcurrentLoads: 4,
            maxMountsPerFrame: 4,
            evictGraceFrames: 1,
            onWorkReady: () =>
            {
                if (gpuDone.Task.IsCompleted) rangeReady.TrySetResult();
            },
            waitForGpuWork: () => gpuDone.Task);

        var mesh = new GeometryMesh
        {
            VertexBase = 0,
            StaticVertexBase = 0,
            VertexCount = 3,
            Bounds = [0, 0, 0, 1],
            Aabb = [-1, -1, -1, 1, 1, 1],
            Sections = [new GeometryMeshSection(0, 4, 2)],
            FirstCluster = 0,
            PageBase = 0,
            PageCount = 4,
            Streaming = new BakedMeshStreaming(
            [
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 0, ClusterCount = 1, VertexCount = 3, Deps = [], ChunkId = "" },
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 1, ClusterCount = 1, VertexCount = 10, Deps = [0], ChunkId = "p1" },
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 2, ClusterCount = 1, VertexCount = 10, Deps = [1], ChunkId = "p2" },
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 3, ClusterCount = 1, VertexCount = 10, Deps = [0], ChunkId = "p3" },
            ]),
        };

        streamer.RegisterMesh(1, mesh);
        var initial = streamer.Stats();
        Assert.Equal(4, initial.Pages.Total);
        Assert.Equal(1, initial.Pages.Resident);
        Assert.Equal(1, initial.Pages.Pinned);

        // Request leaf Page 2: top-down loads ancestor Page 1 first.
        streamer.ProcessFeedback([0x80000000u, 0u, 100u, 0u], submittedFrame: 1);
        await Task.Delay(30);
        streamer.Tick(); // frame 1: mounts Page 1 and kicks off Page 2 load
        Assert.Contains(1, store.Mounted);
        Assert.DoesNotContain(2, store.Mounted);

        await Task.Delay(30);
        streamer.Tick(); // frame 2: mounts Page 2
        Assert.Contains(1, store.Mounted);
        Assert.Contains(2, store.Mounted);
        Assert.Equal(3, streamer.Stats().Pages.Resident);

        // Advance past evictGraceFrames=1 with only Page 0 marked USED; request Page 3.
        streamer.Tick(); // frame 3
        streamer.Tick(); // frame 4
        streamer.ProcessFeedback([0x80000000u, 0u, 0u, 200u], submittedFrame: 4);
        await Task.Delay(30);
        streamer.Tick(); // frame 5: evicts leaf Page 2 first (NOT parent Page 1, NOT pinned Page 0)

        Assert.Single(store.UnmountedOrder);
        Assert.Equal(2, store.UnmountedOrder[0]);
        Assert.Contains(1, store.Mounted);
        Assert.Equal(1, streamer.Stats().Pages.Pinned);
        Assert.Equal(1, streamer.Stats().Counters.Evictions);

        // Complete GPU work so retired Page 2 frees its range, then next tick mounts Page 3.
        gpuDone.SetResult();
        await rangeReady.Task.WaitAsync(TimeSpan.FromSeconds(5));
        streamer.Tick(); // frame 6
        Assert.Contains(3, store.Mounted);
        Assert.Equal(3, streamer.Stats().Pages.Resident);
        Assert.Equal(1, streamer.Stats().Pages.Pinned);
    }

    [Fact]
    public async Task GeometryStreamerIgnoresGpuWorkThatFinishesAfterTheSessionEnds()
    {
        // Budget fits one 10-vertex leaf page: loading Page 2 evicts Page 1, whose range waits on submitted GPU work.
        var store = new FakePageStore(maxVertices: 10);
        var chunks = new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["p1"] = BakedMeshCodec.EncodePage(MakePage(10)),
            ["p2"] = BakedMeshCodec.EncodePage(MakePage(10)),
        };
        var gpuDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var notified = 0;
        var streamer = new GeometryStreamer(
            session: null,
            store,
            (_, chunkId) => Task.FromResult(chunks[chunkId]),
            evictGraceFrames: 1,
            onWorkReady: () => Interlocked.Increment(ref notified),
            waitForGpuWork: () => gpuDone.Task);
        streamer.RegisterMesh(1, new GeometryMesh
        {
            VertexBase = 0,
            StaticVertexBase = 0,
            VertexCount = 3,
            Bounds = [0, 0, 0, 1],
            Aabb = [-1, -1, -1, 1, 1, 1],
            Sections = [new GeometryMeshSection(0, 3, 2)],
            FirstCluster = 0,
            PageBase = 0,
            PageCount = 3,
            Streaming = new BakedMeshStreaming(
            [
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 0, ClusterCount = 1, VertexCount = 3, Deps = [], ChunkId = "" },
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 1, ClusterCount = 1, VertexCount = 10, Deps = [0], ChunkId = "p1" },
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 2, ClusterCount = 1, VertexCount = 10, Deps = [0], ChunkId = "p2" },
            ]),
        });
        streamer.ProcessFeedback([0x80000000u, 100u, 0u], submittedFrame: 1);
        await Task.Delay(30);
        streamer.Tick();
        streamer.Tick();
        streamer.Tick();
        streamer.ProcessFeedback([0x80000000u, 0u, 100u], submittedFrame: 3);
        await Task.Delay(30);
        streamer.Tick();
        Assert.Equal([1], store.UnmountedOrder);

        streamer.Dispose();
        var before = Volatile.Read(ref notified);
        gpuDone.SetResult();
        await Task.Delay(50);
        streamer.Tick();

        Assert.Equal(before, Volatile.Read(ref notified));
        Assert.Empty(store.ReleasedVertices);
    }

    [Fact]
    public async Task GeometryStreamerDropsDependentRequestsWhenAncestorLoadFails()
    {
        var store = new FakePageStore(maxVertices: 40);
        var attempts = 0;
        using var streamer = new GeometryStreamer(
            session: null,
            store,
            (_, _) =>
            {
                attempts++;
                return Task.FromException<byte[]>(new IOException("missing chunk"));
            },
            maxConcurrentLoads: 4,
            maxMountsPerFrame: 4,
            evictGraceFrames: 1,
            onWorkReady: null,
            waitForGpuWork: () => Task.CompletedTask);

        var mesh = new GeometryMesh
        {
            VertexBase = 0,
            StaticVertexBase = 0,
            VertexCount = 3,
            Bounds = [0, 0, 0, 1],
            Aabb = [-1, -1, -1, 1, 1, 1],
            Sections = [new GeometryMeshSection(0, 3, 1)],
            FirstCluster = 0,
            PageBase = 0,
            PageCount = 3,
            Streaming = new BakedMeshStreaming(
            [
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 0, ClusterCount = 1, VertexCount = 3, Deps = [], ChunkId = "" },
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 1, ClusterCount = 1, VertexCount = 10, Deps = [0], ChunkId = "p1" },
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 2, ClusterCount = 1, VertexCount = 10, Deps = [1], ChunkId = "p2" },
            ]),
        };

        streamer.RegisterMesh(1, mesh);
        streamer.ProcessFeedback([0x80000000u, 0u, 100u], submittedFrame: 1);
        await Task.Delay(30);
        Assert.Equal(1, attempts);
        Assert.Equal(0, streamer.Stats().Pages.Requested);
        Assert.Equal(0, streamer.Stats().Pages.Loading);
    }

    private sealed class ListLogger : ISystemLogger
    {
        public List<(string Level, string Message)> Entries { get; } = [];
        public void Debug(string message, JsonNode? data = null) => Entries.Add(("debug", message));
        public void Info(string message, JsonNode? data = null) => Entries.Add(("info", message));
        public void Warn(string message, JsonNode? data = null) => Entries.Add(("warn", message));
        public void Error(string message, JsonNode? data = null) => Entries.Add(("error", message));
    }

    [Fact]
    public async Task GeometryStreamerStopsLoadingAFailedPageAndReportsItOnce()
    {
        var store = new FakePageStore(maxVertices: 40);
        var attempts = 0;
        using var streamer = new GeometryStreamer(
            session: null,
            store,
            (_, _) =>
            {
                attempts++;
                return Task.FromException<byte[]>(new IOException("corrupt chunk"));
            },
            waitForGpuWork: () => Task.CompletedTask);
        streamer.RegisterMesh(7, new GeometryMesh
        {
            VertexBase = 0,
            StaticVertexBase = 0,
            VertexCount = 3,
            Bounds = [0, 0, 0, 1],
            Aabb = [-1, -1, -1, 1, 1, 1],
            Sections = [new GeometryMeshSection(0, 2, 1)],
            FirstCluster = 0,
            PageBase = 0,
            PageCount = 2,
            Streaming = new BakedMeshStreaming(
            [
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 0, ClusterCount = 1, VertexCount = 3, Deps = [], ChunkId = "" },
                new BakedMeshPageMeta { Section = 0, ClusterOffset = 1, ClusterCount = 1, VertexCount = 10, Deps = [0], ChunkId = "p1" },
            ]),
        });

        var log = new ListLogger();
        for (var frame = 1; frame <= 3; frame++)
        {
            streamer.ProcessFeedback([0x80000000u, 100u], submittedFrame: frame);
            await Task.Delay(30);
            streamer.Tick(log);
        }

        Assert.Equal(1, attempts);
        Assert.Equal(1, streamer.Stats().Pages.Failed);
        var error = Assert.Single(log.Entries);
        Assert.Equal("error", error.Level);
        Assert.Contains("corrupt chunk", error.Message);
        Assert.Contains("\"p1\"", error.Message);
    }

    private sealed class StubNativeUpscaler(UpscaleKind kind, bool supported) : INativeUpscaler
    {
        public UpscaleKind Kind { get; } = kind;
        public NativeUpscalerCapabilities Capabilities { get; } = new(true, true, true, true, true);
        public bool IsSupported(GpuAdapterInfo? adapterInfo = null) => supported;
        public UpscaleRecommendation QueryOptimalResolution(UpscaleResolutionQuery query) =>
            UpscaleMath.QueryDefaultResolution(query, Kind);
        public INativeUpscalerContext CreateContext(IGpuDevice device, NativeUpscalerConfig config) =>
            throw new NotSupportedException();
    }

    [Fact]
    public void UpscaleSelectionDefaultsAutoToTsrAndHonorsSupportedNativeAndJitterPeriod()
    {
        Assert.Equal(UpscaleKind.Tsr, UpscaleSelection.ResolveRequestedBackend("auto"));
        Assert.Equal(UpscaleKind.Tsr, UpscaleSelection.ResolveRequestedBackend(null));
        Assert.Null(UpscaleSelection.ResolveRequestedBackend("none"));
        Assert.Equal(UpscaleKind.WgslFsr, UpscaleSelection.ResolveRequestedBackend("wgsl-fsr"));
        Assert.Equal(UpscaleKind.WgslFsr1, UpscaleSelection.ResolveRequestedBackend("wgsl-fsr1"));

        var unsupportedNative = new StubNativeUpscaler(UpscaleKind.Fsr3, supported: false);
        Assert.Equal(UpscaleKind.Tsr, UpscaleSelection.ResolveRequestedBackend("auto", unsupportedNative));
        Assert.Null(UpscaleSelection.ResolveRequestedBackend("fsr3", unsupportedNative));

        var supportedNative = new StubNativeUpscaler(UpscaleKind.Fsr3, supported: true);
        Assert.Equal(UpscaleKind.Fsr3, UpscaleSelection.ResolveRequestedBackend("auto", supportedNative));
        Assert.Equal(UpscaleKind.Fsr3, UpscaleSelection.ResolveRequestedBackend("fsr3", supportedNative));

        var resolved = UpscaleSelection.ResolveFor(new UpscalingSettings("auto", UpscaleQuality.Performance, 0.35f), 1920, 1080);
        Assert.NotNull(resolved);
        Assert.Equal((960u, 540u), resolved!.Value.RenderSize);
        Assert.Equal(UpscaleKind.Tsr, resolved.Value.Upscaling.Backend);
        Assert.Equal("auto", resolved.Value.Upscaling.RequestedBackend);
        Assert.True(resolved.Value.Upscaling.Temporal);
        Assert.Equal(32, resolved.Value.Upscaling.JitterPhaseCount); // ceil(8 * 2^2)

        var fsr1Resolved = UpscaleSelection.ResolveFor(new UpscalingSettings("wgsl-fsr1", UpscaleQuality.Quality, 0f, RenderScale: 0.5f), 128, 128);
        Assert.NotNull(fsr1Resolved);
        Assert.Equal((64u, 64u), fsr1Resolved!.Value.RenderSize);
        Assert.False(fsr1Resolved.Value.Upscaling.Temporal);

        var phases = resolved.Value.Upscaling.JitterPhaseCount;
        var j0 = UpscaleMath.HaltonJitterPx(0, phases);
        var jWrap = UpscaleMath.HaltonJitterPx(phases, phases);
        Assert.Equal(j0, jWrap);
        for (var i = 0; i < phases; i++)
        {
            var (x, y) = UpscaleMath.HaltonJitterPx(i, phases);
            Assert.InRange(x, -0.5, 0.5);
            Assert.InRange(y, -0.5, 0.5);
        }
    }

    [Fact]
    public void ProbeBudgetAllowsDenseIndirectLightInLongRoomsWithoutBakingAtlases()
    {
        var input = new LightmapBakeInput
        {
            Instances = [new()
            {
                Id = 1,
                Mesh = Primitives.CreatePlane(14, 52),
                World = [1,0,0,0, 0,1,0,0, 0,0,1,0],
                Albedo = (.85f, .12f, .04f),
                ReceiveLightmap = false,
            }],
            ImportanceVolumes = [new([-5,.25f,-20, 5,4.25f,20], 1, 1)],
            DirectionalLights = [new((0,1,0), (3,3,3), true)],
            SkyColor = (0,0,0), GroundColor = (0,0,0),
            Settings = new() { Samples = 8 },
        };
        Assert.InRange(LightmapBaker.Bake(input).Stats.ProbeCount, 8, LightmapBaker.MaxProbes);
        var dense = LightmapBaker.Bake(input with { Settings = input.Settings with { ProbeBudget = 2500 } });
        Assert.Empty(dense.Atlases);
        Assert.Equal((11,5,41), dense.Probes!.Dims);
        var center = LightmapBaker.SampleProbeGrid(dense.Probes, (0,1,0)).Irradiance;
        Assert.True(center.R > .2f && center.R > 5*center.G && center.G > center.B);
        var small = LightmapBaker.Bake(input with { Settings = input.Settings with { ProbeBudget = 64 } });
        Assert.InRange(small.Stats.ProbeCount, 8, 64);
    }

    [Fact]
    public void LightmapBakerProducesBitwiseIdenticalRgbmAcrossRepeatedBakesAndInterpolatesProbes()
    {
        var (r0, g0, b0, a0) = LightmapUv.EncodeRgbm(0f, 0f, 0f);
        Assert.Equal((0, 0, 0, 0), (r0, g0, b0, a0));

        var (rh, gh, bh, ah) = LightmapUv.EncodeRgbm(4.0f, 1.5f, 0.25f);
        var (dr, dg, db) = LightmapUv.DecodeRgbm(rh, gh, bh, ah);
        Assert.InRange(dr, 3.85f, 4.15f);
        Assert.InRange(dg, 1.40f, 1.60f);
        Assert.InRange(db, 0.20f, 0.30f);

        var box = Primitives.CreateBox(0.5f, 0.5f, 0.5f);
        var input = new LightmapBakeInput
        {
            Instances =
            [
                new LightmapBakeInstance
                {
                    Id = 10,
                    Mesh = box,
                    World = [1, 0, 0, 0, 0, 1, 0, 0.5f, 0, 0, 1, 0],
                    Albedo = (0.75f, 0.3f, 0.2f),
                },
                new LightmapBakeInstance
                {
                    Id = 2,
                    Mesh = box,
                    World = [4, 0, 0, 0, 0, 0.2f, 0, -0.1f, 0, 0, 4, 0],
                    Albedo = (0.7f, 0.7f, 0.7f),
                },
            ],
            DirectionalLights = [new LightmapDirectionalLight((0.3f, 0.9f, 0.2f), (3f, 2.8f, 2.5f), true)],
            Settings = new LightmapBakeSettings
            {
                AtlasSize = 64,
                TexelsPerUnit = 4f,
                Samples = 8,
                Bounces = 2,
                BakeDirect = true,
                ProbeSpacing = 1.5f,
            },
        };

        var bakeA = LightmapBaker.Bake(input);
        var bakeB = LightmapBaker.Bake(input);
        Assert.Single(bakeA.Atlases);
        Assert.Single(bakeB.Atlases);
        Assert.Equal(bakeA.Atlases[0].Rgbm, bakeB.Atlases[0].Rgbm);
        Assert.Equal(256, bakeA.Atlases[0].Texture.Width);
        Assert.Equal(9, bakeA.Atlases[0].Texture.Levels.Count); // 256..1
        Assert.NotNull(bakeA.Probes);
        Assert.Equal(bakeA.Probes!.Irradiance, bakeB.Probes!.Irradiance);
        Assert.True(bakeA.Stats.BakedTexels > 0);
        Assert.True(bakeA.Stats.AverageIrradiance > 0);

        // Exact trilinear interpolation check on a 2x2x2 probe grid.
        var grid = new LightmapProbeGrid(
            Origin: (0f, 0f, 0f),
            Spacing: (2f, 2f, 2f),
            Dims: (2, 2, 2),
            Irradiance:
            [
                0f, 0f, 0f,  2f, 0f, 0f,
                0f, 4f, 0f,  2f, 4f, 0f,
                0f, 0f, 8f,  2f, 0f, 8f,
                0f, 4f, 8f,  2f, 4f, 8f,
            ]);
        var mid = LightmapBaker.SampleProbeGrid(grid, (1f, 1f, 1f));
        Assert.True(mid.InsideBounds);
        Assert.Equal(1f, mid.Irradiance.R, precision: 5);
        Assert.Equal(2f, mid.Irradiance.G, precision: 5);
        Assert.Equal(4f, mid.Irradiance.B, precision: 5);

        var outside = LightmapBaker.SampleProbeGrid(grid, (5f, -3f, 2f));
        Assert.False(outside.InsideBounds);
        Assert.Equal(2f, outside.Irradiance.R, precision: 5);
        Assert.Equal(0f, outside.Irradiance.G, precision: 5);
        Assert.Equal(8f, outside.Irradiance.B, precision: 5);
    }

    [Fact]
    public void LightmapBakerParallelBakeIsDeterministicAndReusesMip0AtWrapTier()
    {
        var box = Primitives.CreateBox(0.5f, 0.5f, 0.5f);
        var input = new LightmapBakeInput
        {
            Instances =
            [
                new LightmapBakeInstance { Id = 1, Mesh = box, World = [1, 0, 0, -1f, 0, 1, 0, 0.5f, 0, 0, 1, 0], Albedo = (0.8f, 0.2f, 0.2f) },
                new LightmapBakeInstance { Id = 2, Mesh = box, World = [1, 0, 0,  1f, 0, 1, 0, 0.5f, 0, 0, 1, 0], Albedo = (0.2f, 0.8f, 0.2f), Emissive = (0.5f, 0.4f, 0.1f) },
                new LightmapBakeInstance { Id = 3, Mesh = box, World = [5, 0, 0,  0f, 0, 0.2f, 0, -0.1f, 0, 0, 5, 0], Albedo = (0.7f, 0.7f, 0.7f) },
            ],
            DirectionalLights = [new LightmapDirectionalLight((0.3f, 0.9f, 0.2f), (2.5f, 2.4f, 2.2f), true)],
            PointLights = [new LightmapPointLight((0f, 1.5f, 0.5f), (4f, 3f, 2f), 6f)],
            SpotLights = [new LightmapSpotLight((0f, 2.5f, -1f), (0f, -0.9f, 0.4359f), (5f, 5f, 6f), 8f, 0.9f, 0.75f)],
            Settings = new LightmapBakeSettings
            {
                AtlasSize = 256,
                TexelsPerUnit = 2f,
                Samples = 8,
                Bounces = 2,
                BakeDirect = true,
                ProbeSpacing = 2.5f,
            },
        };

        var a = LightmapBaker.Bake(input);
        var b = LightmapBaker.Bake(input);

        Assert.Single(a.Atlases);
        Assert.Same(a.Atlases[0].Rgbm, a.Atlases[0].Texture.Levels[0]);
        Assert.Equal(a.Atlases[0].Linear, b.Atlases[0].Linear);
        Assert.Equal(a.Atlases[0].Rgbm, b.Atlases[0].Rgbm);
        Assert.Equal(a.Probes!.Irradiance, b.Probes!.Irradiance);
        Assert.Equal(a.Stats.BakedTexels, b.Stats.BakedTexels);
        Assert.Equal(BitConverter.DoubleToInt64Bits(a.Stats.AverageIrradiance), BitConverter.DoubleToInt64Bits(b.Stats.AverageIrradiance));
    }

    [Fact]
    public void VfxAssetParsesAndRoundTripsAllEightExampleFilesAndChecksSpawnDeterminism()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        string? vfxDir = null;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir.FullName, "Templates", "Particles", "Assets", "Vfx");
            if (Directory.Exists(candidate))
            {
                vfxDir = candidate;
                break;
            }
            dir = dir.Parent;
        }
        Assert.NotNull(vfxDir);

        var files = Directory.GetFiles(vfxDir!, "*.vfx").OrderBy(static f => f, StringComparer.Ordinal).ToArray();
        Assert.Equal(8, files.Length);

        foreach (var file in files)
        {
            var raw = File.ReadAllText(file);
            var parsed = VfxAsset.ParseToml(raw);
            Assert.Equal(VfxAsset.FormatV1, parsed.Format);
            Assert.NotEmpty(parsed.Emitters);
            Assert.Equal(parsed.Emitters.Count, parsed.TopoOrder.Count);

            var emitted = VfxAsset.EmitToml(parsed);
            var reparsed = VfxAsset.ParseToml(emitted);
            Assert.True(
                JsonNode.DeepEquals(VfxAsset.Write(parsed), VfxAsset.Write(reparsed)),
                $"Round-trip mismatch for {Path.GetFileName(file)}");

            // Closed-form spawn additivity: sum of 60 fine steps equals single 1.0 s step.
            var em = parsed.Emitters[0];
            var fineSum = 0;
            for (var s = 0; s < 60; s++)
            {
                var r = VfxAsset.CountIntervalSpawns(em, s / 60.0, (s + 1) / 60.0, "asset", 1.0);
                fineSum += r.Count;
            }
            var coarse = VfxAsset.CountIntervalSpawns(em, 0.0, 1.0, "asset", 1.0);
            Assert.Equal(coarse.Count, fineSum);
        }

        // Sub-emitter cycle detection (0 -> 1 -> 0).
        const string cyclic = """
            format = "icicle.vfx@1"
            [[emitters]]
            name = "a"
            capacity = 16
            [emitters.spawn.subEmitter]
            source = 1
            trigger = "onDeath"
            count = 1
            [[emitters]]
            name = "b"
            capacity = 16
            [emitters.spawn.subEmitter]
            source = 0
            trigger = "onDeath"
            count = 1
            """;
        var ex = Assert.Throws<VfxException>(() => VfxAsset.ParseToml(cyclic));
        Assert.Contains(ex.Issues, static i => i.Message.Contains("cycle", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void Vfx_more_than_four_sub_emitters_on_one_source_are_rejected()
    {
        var toml = new System.Text.StringBuilder("format = \"icicle.vfx@1\"\n[[emitters]]\nname = \"root\"\ncapacity = 16\n");
        for (var i = 1; i <= 5; i++)
            toml.Append($"[[emitters]]\nname = \"child{i}\"\ncapacity = 16\n[emitters.spawn.subEmitter]\nsource = 0\n");

        var ex = Assert.Throws<VfxException>(() => VfxAsset.ParseToml(toml.ToString()));
        Assert.Contains(ex.Issues, static i => i.Path == "emitters[0]" && i.Message.Contains("at most 4 sub-emitters", StringComparison.Ordinal));

        // Four children on one source still load.
        var four = toml.ToString();
        four = four[..four.LastIndexOf("[[emitters]]", StringComparison.Ordinal)];
        Assert.Equal(5, VfxAsset.ParseToml(four).Emitters.Count);
    }

    [Fact]
    public void Particle_sort_plan_keeps_every_dispatch_within_the_per_dimension_workgroup_limit()
    {
        var plan = ParticleBitonicSorter.Plan([new SortBatchSpec([new SortEmitterRef(0, 1 << 25)], "byDistance", 6, 1)]);

        Assert.All(plan.Dispatches, static d =>
        {
            Assert.InRange(d.X, 1u, 65535u);
            Assert.InRange(d.Y, 1u, 65535u);
            Assert.True((ulong)d.X * d.Y >= (1u << 25) / 512u, "a dispatch must still cover every 512-entry block");
        });
    }

    [Fact]
    public void VfxAsset_VolumetricSmokeFieldsDefaultParseValidateAndRoundTrip()
    {
        const string defaultToml = """
            format = "icicle.vfx@1"
            [[emitters]]
            name = "plain"
            capacity = 32
            [emitters.render]
            mode = "billboard"
            """;
        var plain = VfxAsset.ParseToml(defaultToml);
        Assert.False(plain.Emitters[0].Render.Volumetric);
        Assert.Equal(1.0, plain.Emitters[0].Render.Density, 5);
        Assert.Equal(0.35, plain.Emitters[0].Render.Anisotropy, 5);
        Assert.Equal(0.5, plain.Emitters[0].Render.SelfShadow, 5);

        const string volToml = """
            format = "icicle.vfx@1"
            [[emitters]]
            name = "smoke"
            capacity = 64
            [emitters.render]
            mode = "billboard"
            blend = "alpha"
            lit = true
            volumetric = true
            density = 1.8
            anisotropy = 0.6
            selfShadow = 0.75
            """;
        var parsed = VfxAsset.ParseToml(volToml);
        var rn = parsed.Emitters[0].Render;
        Assert.True(rn.Volumetric);
        Assert.Equal(1.8, rn.Density, 5);
        Assert.Equal(0.6, rn.Anisotropy, 5);
        Assert.Equal(0.75, rn.SelfShadow, 5);

        var emitted = VfxAsset.EmitToml(parsed);
        var reparsed = VfxAsset.ParseToml(emitted);
        Assert.True(JsonNode.DeepEquals(VfxAsset.Write(parsed), VfxAsset.Write(reparsed)));

        const string invalidToml = """
            format = "icicle.vfx@1"
            [[emitters]]
            name = "bad_vol"
            capacity = 16
            [emitters.render]
            mode = "billboard"
            volumetric = true
            density = -0.5
            anisotropy = 0.99
            selfShadow = -0.1
            """;
        var ex = Assert.Throws<VfxException>(() => VfxAsset.ParseToml(invalidToml));
        Assert.Contains(ex.Issues, static i => i.Path == "emitters[0].render.density");
        Assert.Contains(ex.Issues, static i => i.Path == "emitters[0].render.anisotropy");
        Assert.Contains(ex.Issues, static i => i.Path == "emitters[0].render.selfShadow");
    }

    [Fact]
    public void ParticleRendererShader_UsesOrderedSmoothstepEdgesAndMasksRibbonVolumetricNormal()
    {
        var smoothstepLiteral = new Regex(
            @"smoothstep\s*\(\s*(-?\d+(?:\.\d+)?)\s*,\s*(-?\d+(?:\.\d+)?)\s*,",
            RegexOptions.CultureInvariant);

        var matchedAny = false;
        foreach (var (path, source) in ParticleRenderer.Library.Modules)
        {
            foreach (Match m in smoothstepLiteral.Matches(source))
            {
                matchedAny = true;
                var edge0 = double.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture);
                var edge1 = double.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture);
                Assert.True(edge0 < edge1, $"Inverted WGSL smoothstep({edge0}, {edge1}, ...) in {path}");
            }
        }
        Assert.True(matchedAny, "Expected smoothstep literal in ParticleRenderer shader library.");

        var libSrc = ParticleRenderer.Library.Modules["./lib.wesl"];
        Assert.Contains("let nx = select(p_quad.x, 0.0, is_ribbon);", libSrc, StringComparison.Ordinal);
        Assert.DoesNotContain("let sphere_n = normalize(view.camera_right.xyz * p_quad.x", libSrc, StringComparison.Ordinal);
    }

    [Fact]
    public void PbrIndirectLightingLimitsInlinedProbeSamplingOnWebGpu()
    {
        // Some backends inline both sides of a branch. Duplicating the DDGI lookup
        // crashed the SwiftShader GPU process on the first PBR draw.
        var pbr = BuiltInShadingModels.IcicleLibrary.Modules["./pbr.wesl"];
        var gi = DdgiBinding.GiModuleWesl;
        Assert.Equal(1, Regex.Count(pbr, @"\birradiance\s*\("));
        Assert.Equal(1, Regex.Count(gi, @"(?<!fn )\bprobe_irradiance\s*\("));
        Assert.Equal(2, Regex.Count(gi, @"\bddgi_cage_irradiance\s*\(\s*ddgi\b"));
    }

    [Fact]
    public void DdgiCageShader_SamplesGlobalSdfAcrossCascadeBoundariesAndLinksCleanly()
    {
        Assert.Contains("sample_global_sdf(g_sdf_tex, g_sdf_samp, g_sdf_cfg,", DdgiBinding.DdgiCageWesl, StringComparison.Ordinal);
        Assert.DoesNotContain("sample_global_sdf_cascade(", DdgiBinding.DdgiCageWesl, StringComparison.Ordinal);
        Assert.Contains("sample_global_sdf,", DdgiBinding.GiModuleWesl, StringComparison.Ordinal);
    }
}
