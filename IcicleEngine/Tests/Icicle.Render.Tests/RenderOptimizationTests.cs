using System.Numerics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Cull;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Particles;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.Render.VisibilityBuffer;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class RenderOptimizationTests
{
    private sealed class RecordingGpu(IGpu inner) : IGpu
    {
        public RecordingGpuDevice? LastDevice { get; private set; }

        public async Task<IGpuAdapter?> RequestAdapterAsync(GpuRequestAdapterOptions? options = null)
        {
            var a = await inner.RequestAdapterAsync(options);
            return a is null ? null : new RecordingGpuAdapter(a, d => LastDevice = d);
        }

        public GpuTextureFormat GetPreferredCanvasFormat() => inner.GetPreferredCanvasFormat();
        public void Dispose() => inner.Dispose();
    }

    private sealed class RecordingGpuAdapter(IGpuAdapter inner, Action<RecordingGpuDevice> onDevice) : IGpuAdapter
    {
        public IReadOnlySet<string> Features => inner.Features;
        public GpuLimits Limits => inner.Limits;
        public GpuAdapterInfo Info => inner.Info;

        public async Task<IGpuDevice> RequestDeviceAsync(GpuDeviceDescriptor? descriptor = null)
        {
            var d = new RecordingGpuDevice(await inner.RequestDeviceAsync(descriptor));
            onDevice(d);
            return d;
        }

        public void Dispose() => inner.Dispose();
    }

    private sealed class RecordingGpuDevice(IGpuDevice inner) : IGpuDevice
    {
        public GpuLimits? OverrideLimits { get; set; }
        public List<(string Label, ulong Size)> Buffers { get; } = [];

        public string Label { get => inner.Label; set => inner.Label = value; }
        public IReadOnlySet<string> Features => inner.Features;
        public GpuLimits Limits => OverrideLimits ?? inner.Limits;
        public GpuAdapterInfo AdapterInfo => inner.AdapterInfo;
        public IGpuQueue Queue => inner.Queue;
        public Task<GpuDeviceLostInfo> Lost => inner.Lost;
        public event Action<GpuError>? UncapturedError
        {
            add => inner.UncapturedError += value;
            remove => inner.UncapturedError -= value;
        }

        public IGpuBuffer CreateBuffer(GpuBufferDescriptor descriptor)
        {
            Buffers.Add((descriptor.Label, descriptor.Size));
            return inner.CreateBuffer(descriptor);
        }

        public IGpuTexture CreateTexture(GpuTextureDescriptor descriptor) => inner.CreateTexture(descriptor);
        public IGpuSampler CreateSampler(GpuSamplerDescriptor? descriptor = null) => inner.CreateSampler(descriptor);
        public IGpuBindGroupLayout CreateBindGroupLayout(GpuBindGroupLayoutDescriptor descriptor) => inner.CreateBindGroupLayout(descriptor);
        public IGpuPipelineLayout CreatePipelineLayout(GpuPipelineLayoutDescriptor descriptor) => inner.CreatePipelineLayout(descriptor);
        public IGpuBindGroup CreateBindGroup(GpuBindGroupDescriptor descriptor) => inner.CreateBindGroup(descriptor);
        public IGpuShaderModule CreateShaderModule(GpuShaderModuleDescriptor descriptor) => inner.CreateShaderModule(descriptor);
        public IGpuComputePipeline CreateComputePipeline(GpuComputePipelineDescriptor descriptor) => inner.CreateComputePipeline(descriptor);
        public Task? ComputePipelineGate { get; set; }
        public Task<IGpuComputePipeline> CreateComputePipelineAsync(GpuComputePipelineDescriptor descriptor) =>
            ComputePipelineGate is { } gate
                ? gate.ContinueWith(_ => inner.CreateComputePipelineAsync(descriptor), TaskScheduler.Default).Unwrap()
                : inner.CreateComputePipelineAsync(descriptor);
        public IGpuRenderPipeline CreateRenderPipeline(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipeline(descriptor);
        public Task<IGpuRenderPipeline> CreateRenderPipelineAsync(GpuRenderPipelineDescriptor descriptor) => inner.CreateRenderPipelineAsync(descriptor);
        public IGpuCommandEncoder CreateCommandEncoder(GpuCommandEncoderDescriptor? descriptor = null) => inner.CreateCommandEncoder(descriptor);
        public IGpuRenderBundleEncoder CreateRenderBundleEncoder(GpuRenderBundleEncoderDescriptor descriptor) => inner.CreateRenderBundleEncoder(descriptor);
        public IGpuQuerySet CreateQuerySet(GpuQuerySetDescriptor descriptor) => inner.CreateQuerySet(descriptor);
        public void PushErrorScope(GpuErrorFilter filter) => inner.PushErrorScope(filter);
        public Task<GpuError?> PopErrorScopeAsync() => inner.PopErrorScopeAsync();
        public void Destroy() => inner.Destroy();
        public void Dispose() => inner.Dispose();
    }

    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu-opt";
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

    private sealed class ActionViewFeature(string id, Action<IGraphBuilder, ViewContext> setup, IReadOnlyList<string>? publishes = null) : IViewFeature
    {
        public string Id { get; } = id;
        public IReadOnlyList<string>? Before => null;
        public IReadOnlyList<string>? After => null;
        public IReadOnlyList<string>? Publishes { get; } = publishes;
        public void Setup(IGraphBuilder graph, ViewContext view) => setup(graph, view);
    }

    private static async Task<JsonNode?> CallRpcAsync(App app, string methodId, JsonObject? parameters = null)
    {
        var entry = app.Registry.GetEntry(InspectionMethodDefinition.Kind, methodId)
            ?? throw new InvalidOperationException($"RPC method \"{methodId}\" is not registered.");
        return await entry.Value.InvokeAsync(parameters ?? new JsonObject(), new InspectionContext(app, new InspectionConnection()));
    }

    [Fact]
    public async Task VisibilityBufferSkipsUndrawnOpaqueCapacityAndSizesCullWorkFromPrimary()
    {
        using var rawGpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var gpu = new RecordingGpu(rawGpu);
        var host = new TestGpuHost(gpu);
        var app = App.Create(new AppOptions(
            Plugins: [RenderPlugins.Default, VisibilityBufferPlugin.Plugin],
            Host: host));
        await app.StartAsync();
        try
        {
            await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 32, ["height"] = 32 });
            var meshH = app.Assets.Create("icicle.mesh:box", BakedMesh.FromMeshData(Primitives.CreateBox(0.5f, 0.5f, 0.5f)));
            var matH = app.Assets.Create("icicle.material:pbr", MaterialData.Create(BuiltInShadingModels.Pbr));

            const int count = 200;
            for (var i = 0; i < count; i++)
            {
                var e = app.World.Spawn();
                app.World.Insert(e, CoreComponents.Transform.Init(("translation", new[] { i * 2f, 0f, 0f })));
                app.World.Insert(e, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));
            }

            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", VisibilityBufferRenderer.PathId)));

            var recorder = gpu.LastDevice!;
            recorder.Buffers.Clear();
            app.Step(1.0 / 60.0);

            var workSize = recorder.Buffers.Last(b => b.Label.StartsWith("icicle.cullWork.", StringComparison.Ordinal)).Size;
            var expectedChunks = count + (count + ClusterCuller.ChunkSize - 1) / ClusterCuller.ChunkSize;
            var expectedWorkBytes = 4UL * ((ulong)ClusterCuller.WorkHeaderWords + (ulong)expectedChunks * 4UL + (ulong)count * 2UL);
            Assert.Equal(expectedWorkBytes, workSize);

            // Undrawn OpaquePass bucket is omitted under VisibilityBuffer: Prepass + Shadow + Prepass_pass2 = 3 * count (not 4 * count).
            var visSize = recorder.Buffers.Last(b => b.Label.Contains(PublishedResources.VisibleClusters, StringComparison.Ordinal)).Size;
            Assert.Equal(8UL * 3UL * count, visSize);
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task ClusterCullerClampsOccludedAtStorageLimitAndRejectsOversizedVisibleClusters()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var adapter = await gpu.RequestAdapterAsync() ?? throw new InvalidOperationException("No adapter");
        using var rawDevice = await adapter.RequestDeviceAsync(new GpuDeviceDescriptor
        {
            RequiredFeatures = [.. adapter.Features],
            RequiredLimits = GpuSession.BuildRequiredLimits(adapter),
        });
        var recorder = new RecordingGpuDevice(rawDevice);
        using var session = GpuSession.CreateBorrowed(recorder);
        using var geometry = new GeometryPool(session);
        using var instances = new InstancePool(session);
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new GpuExtent3D(16, 16),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        using var basesBuf = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "bases",
            Size = 512,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        using var matBuf = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "mats",
            Size = 64,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
        });
        using var culler = new ClusterCuller(
            session,
            geometry,
            instances,
            new ClusterCullerPassConfig(4, 0, 1, 0u, 3));

        var identity4 = new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };
        var proj = new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, -1, 0, 0, 0.1f, 0 };
        var planes = new float[24];
        var primaryCap = 1000;
        var totalCap = 400;
        var path = new RenderPath("test", ["test.cull"]);
        var view = new RenderView("v", path, target);

        ViewCullFrame MakeFrame(IGraphBuilder g) => new()
        {
            ViewId = "v",
            Width = 16,
            Height = 16,
            ViewFromWorld = identity4,
            Projection = proj,
            CameraPos = [0, 0, 0],
            CameraPlanes = planes,
            ShadowPlanes = planes,
            ShadowTexel = 0.1f,
            SunDirection = [0, 1, 0],
            BucketCount = 1,
            TotalCapacity = totalCap,
            PrimaryCapacity = primaryCap,
            BasesBuffer = basesBuf,
            InstanceBuffer = g.ImportBuffer("inst", instances.Upload(session)),
            MaterialBuffer = g.ImportBuffer("mat", matBuf),
            GeometryBuffer = g.ImportBuffer("geom", geometry.Buffer),
        };

        using var graph = new RenderGraph(session, new RenderGraphOptions
        {
            Features = [new ActionViewFeature("test.cull", (g, _) => culler.SetupPass1(g, MakeFrame(g)))],
        });

        // 4096 B fits chunks (64 * 4 words) + header (20 words) + clamped occluded, but NOT full occluded=1000 (9360 B).
        recorder.OverrideLimits = new GpuLimits { MaxStorageBufferBindingSize = 4096, MaxBufferSize = 4096 };
        var prevErr = Console.Error;
        using var errWriter = new StringWriter();
        Console.SetError(errWriter);
        try
        {
            recorder.Buffers.Clear();
            graph.Render([view]);
            graph.Render([view]);
        }
        finally
        {
            Console.SetError(prevErr);
        }

        var workSize = recorder.Buffers.Last(b => b.Label == "icicle.cullWork.v").Size;
        Assert.True(workSize <= 4096UL, $"Expected cullWork <= 4096 B, got {workSize}");
        var warnLines = errWriter.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Single(warnLines);

        // VisibleClusters exceeding device limit throws cleanly.
        totalCap = 1000;
        primaryCap = 64;
        Console.SetError(TextWriter.Null);
        try
        {
            Assert.Throws<ArgumentOutOfRangeException>(() => graph.Render([view]));

            // 8 * 300_000_000 would overflow signed 32-bit int to negative; must still throw cleanly against 128 MiB limit.
            recorder.OverrideLimits = new GpuLimits { MaxStorageBufferBindingSize = 134_217_728, MaxBufferSize = 268_435_456 };
            totalCap = 300_000_000;
            Assert.Throws<ArgumentOutOfRangeException>(() => graph.Render([view]));
        }
        finally
        {
            Console.SetError(prevErr);
        }
    }

    [Fact]
    public async Task VisibilityBufferTiledLightCullingMatchesForwardPlusAcrossActiveAndOutOfRangeLights()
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
            var meshH = app.Assets.Create("icicle.mesh:box", BakedMesh.FromMeshData(Primitives.CreateBox(0.9f, 0.9f, 0.9f)));
            var matH = app.Assets.Create("icicle.material:white", MaterialData.Create(
                BuiltInShadingModels.Pbr,
                new Dictionary<string, JsonNode?>(StringComparer.Ordinal)
                {
                    ["baseColorFactor"] = MaterialSchema.Vec(0.85, 0.85, 0.85, 1.0),
                    ["metallicFactor"] = JsonValue.Create(0.1),
                    ["roughnessFactor"] = JsonValue.Create(0.45),
                }));

            var cube = app.World.Spawn();
            app.World.Insert(cube, CoreComponents.Transform.Init());
            app.World.Insert(cube, MeshRendererComponents.MeshRenderer.Init(("mesh", meshH), ("material", matH)));

            // Dim primary sun + extra blue directional fill light.
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("color", new[] { 1f, 1f, 1f }), ("intensity", 0.2f), ("castShadows", 0u)));
            app.World.Spawn(
                CoreComponents.Transform.Init(),
                LightingComponents.DirectionalLight.Init(("color", new[] { 0.2f, 0.4f, 1f }), ("intensity", 0.6f), ("castShadows", 0u)));

            // Nearby red point light in front-left + green spot light aimed directly along -Z at the cube.
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { -1.2f, 0.6f, 2.2f })),
                LightingComponents.PointLight.Init(("color", new[] { 1f, 0.15f, 0.1f }), ("intensity", 8f), ("range", 8f)));
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0.4f, 0.2f, 2.6f })),
                LightingComponents.SpotLight.Init(
                    ("color", new[] { 0.1f, 1f, 0.2f }),
                    ("intensity", 12f),
                    ("range", 9f),
                    ("innerAngle", 0.3f),
                    ("outerAngle", 0.65f)));

            // Back-facing bright point light behind the cube (ndl <= 0 on front face).
            app.World.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, -2.0f })),
                LightingComponents.PointLight.Init(("color", new[] { 1f, 0f, 1f }), ("intensity", 50f), ("range", 8f)));

            // 80 distant out-of-range point lights (must span multiple 64-thread culling strides and be culled).
            for (var i = 0; i < 80; i++)
            {
                app.World.Spawn(
                    CoreComponents.Transform.Init(("translation", new[] { 30f + i * 2f, 0f, 0f })),
                    LightingComponents.PointLight.Init(("color", new[] { 1f, 1f, 0f }), ("intensity", 200f), ("range", 1.5f)));
            }

            var cam = app.World.Spawn();
            app.World.Insert(cam, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 3.4f })));
            app.World.Insert(cam, CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 100f)));
            app.World.Insert(cam, CameraComponents.Camera.Init(("path", ForwardPlusRenderer.PathId), ("clearColor", new[] { 0.02f, 0.03f, 0.05f, 1f })));

            var device = Renderer.Of(app).Session.Device;
            device.PushErrorScope(GpuErrorFilter.Validation);
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "fp.png" });

            app.World.Insert(cam, CameraComponents.Camera.Init(("path", VisibilityBufferRenderer.PathId), ("clearColor", new[] { 0.02f, 0.03f, 0.05f, 1f })));
            app.Step(1.0 / 60.0);
            await CallRpcAsync(app, "render.ready");
            app.Step(1.0 / 60.0);
            var vbShot = (JsonObject?)await CallRpcAsync(app, "render.screenshot", new JsonObject { ["path"] = "vb.png" });
            var gpuErr = await device.PopErrorScopeAsync();

            Assert.True(gpuErr is null, $"Unexpected WebGPU validation error: {gpuErr?.Message}");
            foreach (var (key, pipe) in Renderer.Of(app).Session.Pipelines.Entries())
                Assert.True(pipe.Status != PipelineStatus.Failed, $"Pipeline {key} failed: {string.Join("; ", pipe.Diagnostics.Select(d => d.Message))}");
            Assert.False(vbShot!["likelyBlank"]!.GetValue<bool>());

            var fp = host.Images["fp.png"];
            var vb = host.Images["vb.png"];
            var maxDiff = 0;
            for (var y = 0; y < fp.Height; y++)
            {
                for (var x = 0; x < fp.Width; x++)
                {
                    var p = (y * fp.Width + x) * 4;
                    for (var c = 0; c < 3; c++)
                        maxDiff = Math.Max(maxDiff, Math.Abs(fp.Pixels[p + c] - vb.Pixels[p + c]));
                }
            }
            Assert.True(maxDiff <= 2, $"VisibilityBuffer differed from ForwardPlus by max channel delta {maxDiff}.");

            // Sanity-check the cube center is actually lit by red point + green spot + blue directional lights.
            var center = (32 * vb.Width + 32) * 4;
            Assert.True(vb.Pixels[center] > 40 && vb.Pixels[center + 1] > 40 && vb.Pixels[center + 2] > 20,
                $"Expected lit center pixel, got ({vb.Pixels[center]},{vb.Pixels[center + 1]},{vb.Pixels[center + 2]})");
        }
        finally
        {
            await app.DisposeAsync();
        }
    }

    [Fact]
    public async Task GiPublishesNothingUntilItsComputePipelinesAreReady()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var adapter = await gpu.RequestAdapterAsync() ?? throw new InvalidOperationException("No adapter");
        using var rawDevice = await adapter.RequestDeviceAsync(new GpuDeviceDescriptor
        {
            RequiredFeatures = [.. adapter.Features],
            RequiredLimits = GpuSession.BuildRequiredLimits(adapter),
        });
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var recorder = new RecordingGpuDevice(rawDevice) { ComputePipelineGate = gate.Task };
        using var session = GpuSession.CreateBorrowed(recorder);
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1);
        using var textures = new TextureTable(pages.White);
        using var materials = new MaterialTable(BuiltInShadingModels.All, OpaqueGeometry.OpaqueGeometry.MaterialPasses, textures);
        using var instances = new InstancePool(session);
        using var meshSdf = new MeshSdfPool(session);
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new GpuExtent3D(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        using var globalSdf = new GlobalSdf(new GlobalSdfOptions
        {
            Session = session,
            Instances = instances,
            MeshSdf = meshSdf,
            Materials = materials,
            Pages = pages,
            Textures = textures,
            Resolution = 16,
        });
        using var ddgi = new DdgiCascade(session, new StaticFrameInputs());

        bool[] published = [];
        using var graph = new RenderGraph(session, new RenderGraphOptions
        {
            Features =
            [
                new ActionViewFeature(
                    "test.gi",
                    (g, _) =>
                    {
                        var sdf = globalSdf.Record(g);
                        ddgi.Record(g, in sdf);
                    },
                    [
                        PublishedResources.GlobalSdf,
                        PublishedResources.GlobalSurface,
                        PublishedResources.GlobalSdfUniforms,
                        PublishedResources.DdgiUniforms,
                        PublishedResources.DdgiIrradiance,
                        PublishedResources.DdgiDistance,
                        PublishedResources.DdgiProbes,
                    ]),
                new ActionViewFeature(
                    "test.consumer",
                    (g, _) => published =
                    [
                        g.TryPublished(PublishedResources.GlobalSdf) is not null,
                        g.TryPublished(PublishedResources.DdgiUniforms) is not null,
                    ]),
            ],
        });
        var view = new RenderView("v", new RenderPath("test", ["test.gi", "test.consumer"]), target);

        graph.Render([view]);
        Assert.Equal([false, false], published);

        gate.SetResult();
        await globalSdf.ReadyAsync();
        await ddgi.ReadyAsync();
        graph.Render([view]);
        Assert.Equal([true, true], published);
    }

    [Fact]
    public async Task GlobalSdfBrickCullingMatchesAnalyticExactSdfAcrossBatchesAndDegenerateInstances()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1);
        using var textures = new TextureTable(pages.White);
        using var materials = new MaterialTable(BuiltInShadingModels.All, OpaqueGeometry.OpaqueGeometry.MaterialPasses, textures);
        using var instances = new InstancePool(session);
        using var meshSdf = new MeshSdfPool(session);
        using var dummyTarget = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "dummy",
            Size = new GpuExtent3D(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });

        var matSlot = (uint)materials.Add(MaterialData.Create(BuiltInShadingModels.Pbr));
        var boxSdf = meshSdf.Add(null, [-0.5f, -0.5f, -0.5f, 0.5f, 0.5f, 0.5f]);
        var unitSphereR = MathF.Sqrt(0.75f);
        var validBoxes = new List<(Vector3 Center, float HalfExt, float WorldR)>();
        ulong nextEntity = 1;

        void AddBox(Vector3 pos, Vector3 scale, uint sdfId = 0)
        {
            var slot = instances.Allocate(nextEntity++, 1);
            var id = sdfId == 0 ? boxSdf : sdfId;
            instances.Write(slot, new InstanceRecord
            {
                World = [scale.X, 0, 0, pos.X, 0, scale.Y, 0, pos.Y, 0, 0, scale.Z, pos.Z],
                Bounds = [0, 0, 0, unitSphereR],
                FirstCluster = 0,
                ClusterCount = 1,
                Material = matSlot,
                SdfId = id,
            });
            var absS = Vector3.Abs(scale);
            var minS = MathF.Min(absS.X, MathF.Min(absS.Y, absS.Z));
            var maxS = MathF.Max(absS.X, MathF.Max(absS.Y, absS.Z));
            if (minS >= 1e-5f)
                validBoxes.Add((pos, 0.5f * maxS, unitSphereR * maxS));
        }

        // Index 0: degenerate zero-scale instance right at origin (must NOT tighten brick upper bound!).
        AddBox(Vector3.Zero, new Vector3(1f, 0f, 1f));

        // 72 overlapping/nearby boxes (forces Pass 2 to span multiple 64-instance tiled batches).
        for (var i = 0; i < 72; i++)
        {
            var x = 1.6f + (i % 12) * 0.45f;
            var y = -1.5f + ((i / 12) - 2.5f) * 0.6f;
            AddBox(new Vector3(x, y, 0.25f), new Vector3(0.8f, 0.8f, 0.8f));
        }

        // Index 73 (second batch > 64): large box with negative interior voxels at (-2, 0, 0), plus mirrored box.
        AddBox(new Vector3(-2.0f, 0.0f, 0.0f), new Vector3(2.4f, 2.4f, 2.4f));
        AddBox(new Vector3(0.0f, 2.5f, -1.5f), new Vector3(-1.2f, 1.2f, 1.2f));

        // 40 distant boxes far outside cascade 0 (exercises aggressive brick culling).
        for (var i = 0; i < 40; i++)
            AddBox(new Vector3(45f + i * 2f, 0f, 0f), Vector3.One);

        float[] radii = [8f, 24f];
        using var globalSdf = new GlobalSdf(new GlobalSdfOptions
        {
            Session = session,
            Instances = instances,
            MeshSdf = meshSdf,
            Materials = materials,
            Pages = pages,
            Textures = textures,
            CascadeCount = 2,
            Resolution = 16,
            CascadeRadii = radii,
        });
        globalSdf.Update((0f, 0f, 0f), (0f, 0f, 0f));
        await globalSdf.ReadyAsync();

        foreach (var (key, pipe) in session.Pipelines.Entries())
            Assert.True(pipe.Status != PipelineStatus.Failed, $"Pipeline {key} failed: {string.Join("; ", pipe.Diagnostics.Select(d => d.Message))}");

        using var graph = new RenderGraph(session, new RenderGraphOptions
        {
            Features =
            [
                new ActionViewFeature(
                    "test.gsdf",
                    (g, _) => globalSdf.Record(g, markOutputs: true),
                    [PublishedResources.GlobalSdf, PublishedResources.GlobalSurface, PublishedResources.GlobalSdfUniforms]),
            ],
        });
        var path = new RenderPath("test", ["test.gsdf"]);
        var view = new RenderView("v", path, dummyTarget);

        async Task VerifyVolumeAsync(int res)
        {
            session.Device.PushErrorScope(GpuErrorFilter.Validation);
            graph.Render([view]);
            var err = await session.Device.PopErrorScopeAsync();
            Assert.True(err is null, $"Validation error at resolution {res}: {err?.Message}");

            var tex = globalSdf.SdfTexture;
            var width = (int)tex.Width;
            var rowBytes = width * 8;
            var bpr = (uint)((rowBytes + 255) / 256 * 256);
            var totalBytes = (ulong)bpr * (ulong)res * (ulong)res;
            using var staging = session.CreateBuffer(new GpuBufferDescriptor
            {
                Label = "gsdf.readback",
                Size = totalBytes,
                Usage = GpuBufferUsage.CopyDst | GpuBufferUsage.MapRead,
            });
            using (var enc = session.Device.CreateCommandEncoder())
            {
                enc.CopyTextureToBuffer(
                    new GpuTexelCopyTextureInfo { Texture = tex },
                    new GpuTexelCopyBufferInfo { Buffer = staging, BytesPerRow = bpr, RowsPerImage = (uint)res },
                    new GpuExtent3D((uint)width, (uint)res, (uint)res));
                using var cmd = enc.Finish();
                session.Device.Queue.Submit([cmd]);
            }
            await staging.MapAsync(GpuMapMode.Read);
            var raw = staging.GetMappedRange(0, totalBytes).ToArray();
            staging.Unmap();

            var sawNegative = false;
            var maxErr = 0f;
            for (var c = 0; c < 2; c++)
            {
                var voxelSize = (2f * radii[c]) / res;
                var minRadius = c == 0 ? 0f : voxelSize;
                var initD = 0.5f * res * voxelSize;
                for (var z = 0; z < res; z++)
                {
                    for (var y = 0; y < res; y++)
                    {
                        for (var vx = 0; vx < res; vx++)
                        {
                            var p = (new Vector3(vx, y, z) + new Vector3(0.5f - 0.5f * res)) * voxelSize;
                            var expected = initD;
                            for (var i = 0; i < validBoxes.Count; i++)
                            {
                                var (bc, he, wr) = validBoxes[i];
                                if (wr < minRadius) continue;
                                var q = Vector3.Abs(p - bc) - new Vector3(he);
                                var d = Vector3.Max(q, Vector3.Zero).Length() + MathF.Min(MathF.Max(q.X, MathF.Max(q.Y, q.Z)), 0f);
                                if (expected < 0f && d < 0f)
                                {
                                    if (d > expected) expected = d;
                                }
                                else if (d < expected)
                                {
                                    expected = d;
                                }
                            }

                            var x = c * res + vx;
                            var off = (z * res + y) * (int)bpr + x * 8;
                            var actual = (float)BitConverter.ToHalf(raw, off);
                            Assert.True(float.IsFinite(actual), $"Non-finite SDF at c={c} ({vx},{y},{z})");
                            if (actual < -0.1f) sawNegative = true;
                            var diff = MathF.Abs(actual - expected);
                            if (diff > maxErr) maxErr = diff;
                            var tol = MathF.Max(0.02f, MathF.Abs(expected) * 0.005f);
                            Assert.True(diff <= tol, $"SDF mismatch at res={res} c={c} ({vx},{y},{z}): expected={expected:F4}, actual={actual:F4}");
                        }
                    }
                }
            }
            Assert.True(sawNegative, $"Expected at least one negative interior voxel from batch-2 box at res={res}.");
        }

        // Standard multiple-of-4 brick resolution (16) + non-multiple-of-4 resolution (10) where a brick straddles cascades.
        await VerifyVolumeAsync(16);
        globalSdf.Reconfigure(2, 10, radii);
        await VerifyVolumeAsync(10);
    }

    [Fact]
    public async Task GlobalSdfSkipsVoxelizationOnlyWhileEveryInputIsUnchangedAndMatchesAFreshRebuild()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1);
        using var textures = new TextureTable(pages.White);
        using var materials = new MaterialTable(BuiltInShadingModels.All, OpaqueGeometry.OpaqueGeometry.MaterialPasses, textures);
        using var instances = new InstancePool(session);
        using var meshSdf = new MeshSdfPool(session);
        using var dummyTarget = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "dummy",
            Size = new GpuExtent3D(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });

        var matSlot = materials.Add(MaterialData.Create(BuiltInShadingModels.Pbr));
        var boxSdf = meshSdf.Add(null, [-0.5f, -0.5f, -0.5f, 0.5f, 0.5f, 0.5f]);
        ulong nextEntity = 1;
        int AddBox(Vector3 pos, uint sdfId)
        {
            var slot = instances.Allocate(nextEntity++, 1);
            WriteBox(slot, pos, sdfId);
            return slot;
        }
        void WriteBox(int slot, Vector3 pos, uint sdfId) => instances.Write(slot, new InstanceRecord
        {
            World = [1, 0, 0, pos.X, 0, 1, 0, pos.Y, 0, 0, 1, pos.Z],
            Bounds = [0, 0, 0, MathF.Sqrt(0.75f)],
            FirstCluster = 0,
            ClusterCount = 1,
            Material = (uint)matSlot,
            SdfId = sdfId,
        });
        var moving = AddBox(new Vector3(1f, 0f, 0f), boxSdf);
        AddBox(new Vector3(-1.5f, 0.5f, 0f), boxSdf);

        float[] radii = [4f, 12f];
        var resolution = 16;
        var camera = (0f, 0f, 0f);
        GlobalSdf Create() => new(new GlobalSdfOptions
        {
            Session = session,
            Instances = instances,
            MeshSdf = meshSdf,
            Materials = materials,
            Pages = pages,
            Textures = textures,
            CascadeCount = 2,
            Resolution = resolution,
            CascadeRadii = radii,
        });

        using var cached = Create();
        await cached.ReadyAsync();

        async Task<(bool Dispatched, byte[] Sdf, byte[] Surface)> RenderAsync(GlobalSdf sdf)
        {
            sdf.Update(camera, (0f, 0f, 1f));
            using var graph = new RenderGraph(session, new RenderGraphOptions
            {
                Features =
                [
                    new ActionViewFeature(
                        "test.gsdf",
                        (g, _) => sdf.Record(g, markOutputs: true),
                        [PublishedResources.GlobalSdf, PublishedResources.GlobalSurface, PublishedResources.GlobalSdfUniforms]),
                ],
            });
            graph.Render([new RenderView("v", new RenderPath("test", ["test.gsdf"]), dummyTarget)]);
            var dispatched = graph.Snapshot().Passes.Any(p => p.Id.EndsWith("gi.global_sdf", StringComparison.Ordinal) && p.Culled is null);
            return (dispatched, await ReadVolumeAsync(sdf.SdfTexture, 8), await ReadVolumeAsync(sdf.SurfaceTexture, 4));
        }

        async Task<byte[]> ReadVolumeAsync(IGpuTexture tex, int texelBytes)
        {
            var bpr = (uint)((tex.Width * texelBytes + 255) / 256 * 256);
            var total = (ulong)bpr * tex.Height * tex.DepthOrArrayLayers;
            using var staging = session.CreateBuffer(new GpuBufferDescriptor
            {
                Label = "gsdf.readback",
                Size = total,
                Usage = GpuBufferUsage.CopyDst | GpuBufferUsage.MapRead,
            });
            using (var enc = session.Device.CreateCommandEncoder())
            {
                enc.CopyTextureToBuffer(
                    new GpuTexelCopyTextureInfo { Texture = tex },
                    new GpuTexelCopyBufferInfo { Buffer = staging, BytesPerRow = bpr, RowsPerImage = tex.Height },
                    new GpuExtent3D(tex.Width, tex.Height, tex.DepthOrArrayLayers));
                using var cmd = enc.Finish();
                session.Device.Queue.Submit([cmd]);
            }
            await staging.MapAsync(GpuMapMode.Read);
            var raw = staging.GetMappedRange(0, total).ToArray();
            staging.Unmap();
            return raw;
        }

        async Task StepAsync(string change, bool expectDispatch)
        {
            var (dispatched, sdf, surface) = await RenderAsync(cached);
            using var fresh = Create();
            var reference = await RenderAsync(fresh);
            Assert.True(reference.Dispatched, $"A fresh Global SDF did not voxelize after: {change}");
            Assert.True(dispatched == expectDispatch, $"Voxelization dispatched={dispatched}, expected {expectDispatch} after: {change}");
            Assert.True(reference.Sdf.AsSpan().SequenceEqual(sdf), $"Global SDF volume differs from a fresh rebuild after: {change}");
            Assert.True(reference.Surface.AsSpan().SequenceEqual(surface), $"Global Surface volume differs from a fresh rebuild after: {change}");
        }

        await StepAsync("first frame", true);
        await StepAsync("no change", false);
        await StepAsync("second unchanged frame", false);

        WriteBox(moving, new Vector3(1.75f, 0f, 0f), boxSdf);
        await StepAsync("instance move", true);
        await StepAsync("no change after instance move", false);

        materials.Set(matSlot, MaterialData.Create(BuiltInShadingModels.Pbr, new Dictionary<string, JsonNode?>
        {
            ["baseColorFactor"] = new JsonArray(0.2, 0.9, 0.3, 1.0),
        }));
        await StepAsync("material change", true);

        pages.Add(new BakedTexture
        {
            ColorSpace = TextureColorSpace.Srgb,
            Usage = TextureUsage.Atlas,
            Sampler = SamplerKind.LinearClamp,
            SourceSize = (4, 4),
            Width = 4,
            Height = 4,
            Levels = [Enumerable.Repeat((byte)200, 4 * 4 * 4).ToArray()],
        });
        await StepAsync("texture page write", true);

        var tallSdf = meshSdf.Add(null, [-0.25f, -1f, -0.25f, 0.25f, 1f, 0.25f]);
        await StepAsync("mesh sdf add", true);
        WriteBox(moving, new Vector3(1.75f, 0f, 0f), tallSdf);
        await StepAsync("instance switches mesh sdf", true);

        instances.MarkGpuWrite();
        await StepAsync("gpu write to instance records", true);

        pages.MarkRenderTargetsWritten();
        await StepAsync("render target copy into texture pages", true);

        camera = (0.05f, 0f, 0f);
        await StepAsync("camera move inside one snap cell", false);
        camera = (3f, 0f, 0f);
        await StepAsync("camera move across the snap", true);

        resolution = 12;
        cached.Reconfigure(2, resolution, radii);
        await StepAsync("reconfigure", true);
        await StepAsync("no change after reconfigure", false);
    }

    [Fact]
    public async Task ClusterCullerFoldsIndirectDispatchInto2DAbove65535Chunks()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var geometry = new GeometryPool(session);
        using var instances = new InstancePool(session);
        var box = geometry.Add(Primitives.CreateBox(0.5f, 0.5f, 0.5f));
        var section = Assert.Single(box.Sections);
        Assert.Equal(1, section.ClusterCount);

        const int count = 65_600; // > WebGPU 65,535 maxComputeWorkgroupsPerDimension (folds to 65535 x 2 x 1).
        var world = (float[])ViewMath.Identity3x4.Clone();
        world[11] = -5f;
        var bounds = new[] { 0f, 0f, 0f, 1f };
        for (var i = 0; i < count; i++)
        {
            var slot = instances.Allocate((1UL << 32) | (uint)(i + 1), 1);
            instances.Write(slot, new InstanceRecord
            {
                World = world,
                Bounds = bounds,
                FirstCluster = (uint)section.FirstCluster,
                ClusterCount = (uint)section.ClusterCount,
                Material = 0u,
                Flags = 0u,
                PageBase = uint.MaxValue,
            });
        }

        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new GpuExtent3D(16, 16),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        using var basesBuf = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "bases",
            Size = 512,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.Uniform | GpuBufferUsage.CopyDst,
        });
        using var matBuf = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "mats",
            Size = 64,
            Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst,
        });
        using var dispatchReadback = session.CreateBuffer(new GpuBufferDescriptor
        {
            Label = "dispatch-readback",
            Size = 32,
            Usage = GpuBufferUsage.CopyDst | GpuBufferUsage.MapRead,
        });
        using var culler = new ClusterCuller(
            session,
            geometry,
            instances,
            new ClusterCullerPassConfig(4, 0, 1, 0u, 3),
            new VirtualGeometryOptions { EnableOcclusion = false, EnableConeCull = false, EnableLodCut = false });

        var identity4 = new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1 };
        var proj = new float[] { 1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, -1, 0, 0, 0.1f, 0 };
        var planes = new float[24];
        for (var p = 0; p < 6; p++) planes[p * 4 + 3] = 100f;

        var path = new RenderPath("test", ["test.cull"]);
        var view = new RenderView("v", path, target);
        using var graph = new RenderGraph(session, new RenderGraphOptions
        {
            Features =
            [
                new ActionViewFeature("test.cull", (g, _) =>
                {
                    var state = culler.SetupPass1(g, new ViewCullFrame
                    {
                        ViewId = "v",
                        Width = 16,
                        Height = 16,
                        ViewFromWorld = identity4,
                        Projection = proj,
                        CameraPos = [0, 0, 0],
                        CameraPlanes = planes,
                        ShadowPlanes = planes,
                        ShadowTexel = 0.1f,
                        SunDirection = [0, 1, 0],
                        BucketCount = 1,
                        TotalCapacity = count * 3,
                        PrimaryCapacity = count,
                        BasesBuffer = basesBuf,
                        InstanceBuffer = g.ImportBuffer("inst", instances.Upload(session)),
                        MaterialBuffer = g.ImportBuffer("mat", matBuf),
                        GeometryBuffer = g.ImportBuffer("geom", geometry.Buffer),
                    });
                    var dst = g.ImportBuffer("dispatch-rb", dispatchReadback);
                    g.CopyPass(
                        "copy-dispatch",
                        new PassDeclaration
                        {
                            Reads = [GraphAccess.Read(state.CullDispatch, GraphBufferUsage.CopySrc)],
                            Writes = [GraphAccess.Write(dst, GraphBufferUsage.CopyDst)],
                        },
                        (enc, r) => enc.CopyBufferToBuffer(r.Buffer(state.CullDispatch), 0, r.Buffer(dst), 0, 32));
                    g.Output(dst);
                    g.Output(state.CullWork);
                }),
            ],
        });

        await culler.ReadyAsync();
        graph.Render([view]);

        await dispatchReadback.MapAsync(GpuMapMode.Read);
        var args = MemoryMarshal.Cast<byte, uint>(dispatchReadback.GetMappedRange(0, 32)).ToArray();
        dispatchReadback.Unmap();
        Assert.Equal(65_535u, args[0]);
        Assert.Equal(2u, args[1]);
        Assert.Equal(1u, args[2]);

        var stats = await culler.ReadStatsAsync("v");
        Assert.Equal((uint)count, stats.CandidateClusters);
    }

    [Fact]
    public async Task ParticleSortOrdersFewLiveParticlesInLargeCapacityBatchOldestFirst()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var sorter = new ParticleBitonicSorter(session);

        const int cap = 4096; // padded past one 512-entry block, so global and merge steps run
        const int alive = 600;
        var particleWords = new float[cap * 16];
        for (var i = 0; i < alive; i++) particleWords[i * 16 + 3] = (i * 37 % alive) / 10f; // distinct ages
        var lists = new uint[3 * cap];
        for (var i = 0; i < alive; i++) lists[cap + i] = (uint)i;
        var config = new uint[ParticleSimulator.EmitterConfigBytes / 4];
        config[12] = 0u; // pool.x particle base
        config[13] = cap; // pool.y capacity
        var counters = new uint[16];
        counters[0] = alive; // alive_in, ping_pong 0

        IGpuBuffer Upload(string label, ReadOnlySpan<byte> bytes)
        {
            var b = session.CreateBuffer(new GpuBufferDescriptor { Label = label, Size = (ulong)bytes.Length, Usage = GpuBufferUsage.Storage | GpuBufferUsage.CopyDst });
            session.Device.Queue.WriteBuffer(b, 0, bytes);
            return b;
        }
        using var particlesBuf = Upload("particles", MemoryMarshal.AsBytes(particleWords.AsSpan()));
        using var listsBuf = Upload("lists", MemoryMarshal.AsBytes(lists.AsSpan()));
        using var configsBuf = Upload("configs", MemoryMarshal.AsBytes(config.AsSpan()));
        using var countersBuf = Upload("counters", MemoryMarshal.AsBytes(counters.AsSpan()));
        const int readBytes = (alive + 1) * ParticleBitonicSorter.SortEntryBytes;
        using var readback = session.CreateBuffer(new GpuBufferDescriptor { Label = "sort-readback", Size = readBytes, Usage = GpuBufferUsage.CopyDst | GpuBufferUsage.MapRead });
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "target",
            Size = new GpuExtent3D(16, 16),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });

        var view = new RenderView("v", new RenderPath("test", ["test.sort"]), target);
        using var graph = new RenderGraph(session, new RenderGraphOptions
        {
            Features =
            [
                new ActionViewFeature("test.sort", (g, _) =>
                {
                    var result = sorter.Encode(
                        g,
                        "test.sort.pass",
                        [new SortBatchSpec([new SortEmitterRef(0, cap)], "byAge", 6, 1)],
                        new SortCamera((0f, 0f, 0f), (0f, 0f, -1f), false),
                        new SortGraphHandles(g.ImportBuffer("particles", particlesBuf), g.ImportBuffer("lists", listsBuf), g.ImportBuffer("configs", configsBuf), g.ImportBuffer("counters", countersBuf)))!;
                    var dst = g.ImportBuffer("sort-rb", readback);
                    g.CopyPass(
                        "copy-sort",
                        new PassDeclaration
                        {
                            Reads = [GraphAccess.Read(result.SortEntries, GraphBufferUsage.CopySrc)],
                            Writes = [GraphAccess.Write(dst, GraphBufferUsage.CopyDst)],
                        },
                        (enc, r) => enc.CopyBufferToBuffer(r.Buffer(result.SortEntries), 0, r.Buffer(dst), 0, readBytes));
                    g.Output(dst);
                }),
            ],
        });

        await sorter.ReadyAsync();
        graph.Render([view]);

        await readback.MapAsync(GpuMapMode.Read);
        var entries = MemoryMarshal.Cast<byte, uint>(readback.GetMappedRange(0, readBytes)).ToArray();
        readback.Unmap();
        var expected = Enumerable.Range(0, alive).OrderByDescending(i => i * 37 % alive).Select(i => (uint)i).ToArray();
        var slots = Enumerable.Range(0, alive).Select(i => entries[i * 4 + 1]).ToArray();
        Assert.Equal(expected, slots);
        Assert.Equal(0xffffffffu, entries[alive * 4]);
    }
}
