using System.Numerics;
using Icicle.Core;
using Icicle.Gpu;
using Icicle.Render.Deform;
using Icicle.Render.Extract;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Gi;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class RenderHardeningUnitTests
{
    private static BakedMesh BuildTwoSectionSkinnedMesh()
    {
        var box = Primitives.CreateBox(0.5f, 0.5f, 0.5f);
        var vCount = box.Positions.Length / 3;
        var clusters = new uint[8];
        box.Clusters.AsSpan(0, 4).CopyTo(clusters.AsSpan(0, 4));
        box.Clusters.AsSpan(0, 4).CopyTo(clusters.AsSpan(4, 4));
        var bounds = new float[16];
        box.ClusterBounds.AsSpan(0, 8).CopyTo(bounds.AsSpan(0, 8));
        box.ClusterBounds.AsSpan(0, 8).CopyTo(bounds.AsSpan(8, 8));

        var joints = new ushort[vCount * 4];
        var weights = new ushort[vCount * 4];
        for (var i = 0; i < vCount; i++) weights[i * 4] = 65535;

        var mesh = new BakedMesh
        {
            Bounds = box.Bounds,
            Sections = [new MeshSection(0, 1, 1), new MeshSection(1, 1, 1)],
            BakedSections = [new BakedMeshSection("", 0, 1, 1), new BakedMeshSection("", 1, 1, 1)],
            Clusters = clusters,
            ClusterBounds = bounds,
            ClusterVertices = box.ClusterVertices,
            ClusterTriangles = box.ClusterTriangles,
            Positions = box.Positions,
            Normals = box.Normals,
            Attributes = box.Attributes,
            Uv1 = box.Uv1,
            Joints = joints,
            Weights = weights,
            Skin = new BakedSkin
            {
                Joints = ["root"],
                SkeletonIndices = [0u],
                InverseBindMatrices = [.. ViewMath.Identity4x4],
            },
        };
        var deform = Deformer.BuildDeformData(mesh);
        return mesh with { Deform = deform };
    }

    private static BakedEnvMap BuildSolidEnv(Vector3 color)
    {
        const int faceSize = 8;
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

    [Fact]
    public async Task DeformerCollectDeformedDraws_SkipsAlphaModeBlendSections()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1);
        using var textures = new TextureTable(pages.White);
        using var geometry = new GeometryPool(session);
        using var instances = new InstancePool(session);
        using var fp = new ForwardPlusRenderer(new OpaqueGeometryOptions
        {
            Session = session,
            Geometry = geometry,
            Instances = instances,
            Pages = pages,
            Textures = textures,
            Views = new RenderViews(),
            Frame = new StaticFrameInputs(),
            Models = [BuiltInShadingModels.Pbr, BuiltInShadingModels.Unlit],
        });
        using var deformer = new Deformer(session, geometry, instances);

        var opaqueMat = fp.Materials.Add(MaterialData.Create(BuiltInShadingModels.Pbr));
        var blendMat = fp.Materials.Add(MaterialData.Create(
            BuiltInShadingModels.Pbr,
            renderState: new RenderState { AlphaMode = AlphaMode.Blend }));

        var baked = BuildTwoSectionSkinnedMesh();
        var gm = geometry.Add(baked);
        var entity = new Entity(101);
        var deformBase = deformer.Place(entity, gm);
        Assert.NotNull(deformBase);

        var firstSlot = instances.Allocate(entity.Raw, 2);
        instances.Write(firstSlot, new InstanceRecord
        {
            World = (float[])ViewMath.Identity3x4.Clone(),
            Bounds = gm.Bounds,
            FirstCluster = (uint)gm.Sections[0].FirstCluster,
            ClusterCount = (uint)gm.Sections[0].ClusterCount,
            LeafClusterCount = (uint)gm.Sections[0].LeafClusterCount,
            Material = (uint)opaqueMat,
            Flags = InstancePool.FlagDeformed,
            DeformVertexBase = deformBase!.Value,
            StaticVertexBase = (uint)gm.StaticVertexBase,
        });
        instances.Write(firstSlot + 1, new InstanceRecord
        {
            World = (float[])ViewMath.Identity3x4.Clone(),
            Bounds = gm.Bounds,
            FirstCluster = (uint)gm.Sections[1].FirstCluster,
            ClusterCount = (uint)gm.Sections[1].ClusterCount,
            LeafClusterCount = (uint)gm.Sections[1].LeafClusterCount,
            Material = (uint)blendMat,
            Flags = InstancePool.FlagDeformed,
            DeformVertexBase = deformBase.Value,
            StaticVertexBase = (uint)gm.StaticVertexBase,
        });

        await session.Pipelines.ReadyAsync();
        deformer.Pose(new DeformFrame(
            Joints: (float[])ViewMath.Identity3x4.Clone(),
            Weights: [],
            Instances: new Dictionary<Entity, DeformPose>
            {
                [entity] = new DeformPose((float[])ViewMath.Identity3x4.Clone(), Joints: 0u),
            }));

        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = [.. deformer.Features] });
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "t",
            Size = new(4, 4),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment,
        });
        graph.Render([new RenderView("v", new RenderPath("p", []), target)]);

        var draws = new List<DeformedClusterDraw>();
        deformer.CollectDeformedDraws(draws);

        Assert.Single(draws);
        Assert.Equal((uint)firstSlot, draws[0].Slot);
        Assert.Equal((uint)gm.Sections[0].FirstCluster, draws[0].ClusterIndex);
    }

    [Fact]
    public async Task ReflectionProbeRuntimeStore_CachesPackedUboWhenUnchanged_AndInvalidatesOnBakeOrClear()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var pages = new TexturePages(
            session,
            new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1),
            bindGroup: 1,
            groups: TexturePages.DefaultGroupsFor(session.Features));
        using var textures = new TextureTable(pages.White);
        using var store = new ReflectionProbeRuntimeStore();

        var env1 = BuildSolidEnv(new Vector3(1f, 0f, 0f));
        var env2 = BuildSolidEnv(new Vector3(0f, 1f, 0f));
        store.SetBaked(42UL, env1);

        IReadOnlyList<ExtractedReflectionProbe> probes =
        [
            new ExtractedReflectionProbe(
                42UL,
                Vector3.Zero,
                Vector3.UnitX,
                Vector3.UnitY,
                Vector3.UnitZ,
                new Vector3(4f, 4f, 4f),
                0.5f,
                true,
                1f,
                0,
                Vector3.Zero,
                0u,
                null),
        ];

        var (bytes1, count1) = store.SyncAndPack(probes, session, pages, textures);
        var (bytes2, count2) = store.SyncAndPack(probes, session, pages, textures);
        Assert.Equal(1, count1);
        Assert.Equal(1, count2);
        Assert.NotNull(bytes1);
        Assert.Same(bytes1, bytes2);

        store.SetBaked(42UL, env2);
        var (bytes3, count3) = store.SyncAndPack(probes, session, pages, textures);
        Assert.Equal(1, count3);
        Assert.NotNull(bytes3);
        Assert.NotSame(bytes1, bytes3);

        store.Clear(42UL);
        var (bytes4, count4) = store.SyncAndPack(probes, session, pages, textures);
        Assert.Null(bytes4);
        Assert.Equal(0, count4);
    }

    private static BakedMesh BuildManyClusterMesh(int clusterCount)
    {
        var quad = Primitives.CreateQuad(0.2f, 0.2f);
        var clusters = new uint[clusterCount * 4];
        var bounds = new float[clusterCount * 8];
        for (var i = 0; i < clusterCount; i++)
        {
            quad.Clusters.AsSpan(0, 4).CopyTo(clusters.AsSpan(i * 4, 4));
            quad.ClusterBounds.AsSpan(0, 8).CopyTo(bounds.AsSpan(i * 8, 8));
        }
        return new BakedMesh
        {
            Bounds = quad.Bounds,
            Sections = [new MeshSection(0, clusterCount, clusterCount)],
            BakedSections = [new BakedMeshSection("", 0, clusterCount, clusterCount)],
            Clusters = clusters,
            ClusterBounds = bounds,
            ClusterVertices = quad.ClusterVertices,
            ClusterTriangles = quad.ClusterTriangles,
            Positions = quad.Positions,
            Normals = quad.Normals,
            Attributes = quad.Attributes,
            Uv1 = quad.Uv1,
        };
    }

    [Fact]
    public async Task ClusterCull_AccountsForLargeTransparentMeshClusters_WithoutDroppingTrailingOpaqueInstance()
    {
        const int transparentClusters = 4200; // ceil(4200 / 64) = 66 chunks > default 64-chunk floor
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var pages = new TexturePages(session, new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1), bindGroup: 1);
        using var textures = new TextureTable(pages.White);
        using var geometry = new GeometryPool(session);
        using var instances = new InstancePool(session);
        var frameInputs = new StaticFrameInputs
        {
            Lighting = Lighting.Default,
            CastShadows = false,
            PostProcess = new PostProcessSettings { Tonemap = TonemapOperator.None, Exposure = 0f },
        };
        using var fp = new ForwardPlusRenderer(new OpaqueGeometryOptions
        {
            Session = session,
            Geometry = geometry,
            Instances = instances,
            Pages = pages,
            Textures = textures,
            Views = new RenderViews(),
            Frame = frameInputs,
            Models = [BuiltInShadingModels.Pbr, BuiltInShadingModels.Unlit],
        });
        var features = new List<IRenderFeature>(fp.Features) { Icicle.Render.Features.CompositeFeature.Create(session, frameInputs) };
        using var graph = new RenderGraph(session, new RenderGraphOptions { Features = features });
        var path = fp.Path with { Features = features.Select(static f => f.Id).ToArray() };

        var transMat = fp.Materials.Add(MaterialData.Create(
            BuiltInShadingModels.Unlit,
            new Dictionary<string, System.Text.Json.Nodes.JsonNode?>(StringComparer.Ordinal)
            {
                ["baseColorFactor"] = new System.Text.Json.Nodes.JsonArray(0.0, 0.0, 0.0, 0.01),
            },
            renderState: new RenderState { AlphaMode = AlphaMode.Blend, DoubleSided = true }));
        var opaqueGreenMat = fp.Materials.Add(MaterialData.Create(
            BuiltInShadingModels.Unlit,
            new Dictionary<string, System.Text.Json.Nodes.JsonNode?>(StringComparer.Ordinal)
            {
                ["baseColorFactor"] = new System.Text.Json.Nodes.JsonArray(0.0, 1.0, 0.0, 1.0),
            }));

        var bigTransGm = geometry.Add(BuildManyClusterMesh(transparentClusters));
        var boxGm = geometry.Add(BakedMesh.FromMeshData(Primitives.CreateBox(1.5f, 1.5f, 1.5f)));

        // Slot 0: large transparent mesh placed inside camera frustum (offset left so it does not cover center).
        var transSlot = instances.Allocate(10UL, 1);
        var transWorld = (float[])ViewMath.Identity3x4.Clone();
        transWorld[3] = -1.5f;
        instances.Write(transSlot, new InstanceRecord
        {
            World = transWorld,
            Bounds = bigTransGm.Bounds,
            FirstCluster = (uint)bigTransGm.Sections[0].FirstCluster,
            ClusterCount = (uint)bigTransGm.Sections[0].ClusterCount,
            LeafClusterCount = (uint)bigTransGm.Sections[0].LeafClusterCount,
            Material = (uint)transMat,
            StaticVertexBase = (uint)bigTransGm.StaticVertexBase,
        });

        // Slot 1: trailing opaque green box at origin (directly in front of camera).
        var opaqueSlot = instances.Allocate(11UL, 1);
        instances.Write(opaqueSlot, new InstanceRecord
        {
            World = (float[])ViewMath.Identity3x4.Clone(),
            Bounds = boxGm.Bounds,
            FirstCluster = (uint)boxGm.Sections[0].FirstCluster,
            ClusterCount = (uint)boxGm.Sections[0].ClusterCount,
            LeafClusterCount = (uint)boxGm.Sections[0].LeafClusterCount,
            Material = (uint)opaqueGreenMat,
            StaticVertexBase = (uint)boxGm.StaticVertexBase,
        });

        const int size = 32;
        using var target = session.CreateTexture(new GpuTextureDescriptor
        {
            Label = "cull_budget_target",
            Size = new GpuExtent3D(size, size, 1),
            Format = GpuTextureFormat.Rgba8Unorm,
            Usage = GpuTextureUsage.RenderAttachment | GpuTextureUsage.CopySrc,
        });
        float[] camTransform = [1, 0, 0, 0, 0, 1, 0, 0, 0, 0, 1, 4.0f];
        var proj = CameraComponents.ProjectionMatrix(
            new ProjectionData { Kind = "perspective", FovY = MathF.PI / 3f, Near = 0.1f, Far = 50f },
            size,
            size);
        var rv = new CameraView
        {
            Id = "main",
            Camera = Entity.None,
            Path = path,
            Target = target,
            Viewport = (0, 0, size, size),
            Projection = proj,
            Transform = camTransform,
            ClearColor = [0f, 0f, 0f, 1f],
        }.ToRenderView(new GpuColor(0, 0, 0, 1));

        graph.Render([rv]);
        await session.Pipelines.ReadyAsync();
        graph.Render([rv]);

        var snap = graph.Snapshot();
        var workRes = snap.Resources.Single(r => r.Name.EndsWith("/icicle.cullWork", StringComparison.Ordinal));
        var visibleRes = snap.Resources.Single(r => r.Name.EndsWith("/icicle.visibleClusters", StringComparison.Ordinal));
        // Must size cullWork for >= 68 chunks (2 instances + ceil(4201 / 64) = 68 -> (20 + 68*4 + 64*2)*4 = 1680 B).
        Assert.True(workRes.Size[0] >= 1680UL, $"Expected cullWork buffer >= 1680 B for transparent chunk budget, got {workRes.Size[0]} B.");
        // Must NOT bloat visibleClusters with opaque draw slots for the 4200 transparent clusters.
        Assert.True(visibleRes.Size[0] < 1024UL, $"Expected visibleClusters buffer to stay compact without transparent draw slots, got {visibleRes.Size[0]} B.");

        var pixels = await session.ReadTextureAsync(target);
        var centerIdx = (size / 2 * size + size / 2) * 4;
        Assert.True(pixels[centerIdx + 1] > 180 && pixels[centerIdx] < 40,
            $"Expected trailing opaque green box not to be dropped by transparent chunk overflow, got RGB=({pixels[centerIdx]},{pixels[centerIdx + 1]},{pixels[centerIdx + 2]}).");
    }

    [Fact]
    public async Task AssetStore_HasPendingWork_DetectsQueuedCommitWorkBeforeApplyPending()
    {
        var source = new MemoryAssetSource("test.mem", "", new Dictionary<string, byte[]>(StringComparer.Ordinal)
        {
            ["a.bin"] = [1, 2, 3, 4],
        });
        var kind = new AssetKindDefinition(
            "test.blob",
            static (bytes, _) => ValueTask.FromResult<object>(bytes.ToArray()),
            extensions: [".bin"]);
        var plugin = new PluginDefinition("test.assets", register: [source, kind]);

        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var store = app.Assets;
        Assert.False(store.HasPendingWork);

        var handle = store.Load("test.blob:a.bin");
        Assert.NotEqual(0u, handle);
        // Wait for background decode task to finish and enqueue into _commitQueue without applying.
        await store.SettledAsync();
        Assert.True(store.SettledAsync().IsCompleted);
        Assert.True(store.HasPendingWork, "HasPendingWork must report true while completed loads await ApplyPending.");

        Assert.Equal(1, store.ApplyPending());
        Assert.False(store.HasPendingWork);

        // Queued release also sets HasPendingWork until ApplyPending drains _commitQueue.
        Assert.True(store.Release("test.blob:a.bin"));
        Assert.True(store.SettledAsync().IsCompleted);
        Assert.True(store.HasPendingWork, "HasPendingWork must report true while queued releases await ApplyPending.");
        Assert.Equal(1, store.ApplyPending());
        Assert.False(store.HasPendingWork);
    }

    [Fact]
    public async Task SkyFeature_GetHdriResources_SkipsDisposedSessionWithoutRegisteringPipelineAndDeduplicatesParallelCalls()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);

        // 1. Already-disposed session must return null without registering into PipelineCache.
        var disposedSession = await GpuSession.CreateAsync(gpu);
        var disposedPages = new TexturePages(
            disposedSession,
            new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1),
            bindGroup: 1);
        disposedSession.Dispose();

        var afterDispose = Icicle.Render.Features.SkyFeature.GetHdriResources(disposedSession, disposedPages);
        Assert.Null(afterDispose);
        Assert.Empty(disposedSession.Pipelines.Entries());
        disposedPages.Dispose();

        // 2. Concurrent calls on a live session share a single resource instance and compile cleanly.
        using var liveSession = await GpuSession.CreateAsync(gpu);
        using var livePages = new TexturePages(
            liveSession,
            new TexturePageGroup(GpuTextureFormat.Rgba8UnormSrgb, 1, 1),
            bindGroup: 1);

        var start = new ManualResetEventSlim(false);
        var tasks = Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() =>
            {
                start.Wait();
                return Icicle.Render.Features.SkyFeature.GetHdriResources(liveSession, livePages);
            }))
            .ToArray();
        start.Set();
        var results = await Task.WhenAll(tasks);

        Assert.All(results, r => Assert.NotNull(r));
        Assert.All(results, r => Assert.Same(results[0], r));
        await liveSession.Pipelines.ReadyAsync();
        Assert.Equal(PipelineStatus.Ready, results[0]!.Pipeline.Status);
        Assert.NotNull(results[0]!.Pipeline.Pipeline);
    }

    [Fact]
    public async Task ReflectionProbeRuntimeStore_ReleaseSlot_DoesNotThrowWhenPagesLackSrgbWhiteAtlas()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        using var session = await GpuSession.CreateAsync(gpu);
        using var pages = new TexturePages(
            session,
            new TexturePageGroup(GpuTextureFormat.Rgba8Unorm, 1, 1),
            bindGroup: 1,
            groups: [new TexturePageGroup(GpuTextureFormat.Rgba8Unorm, 256, 4)]);
        using var textures = new TextureTable();
        using var store = new ReflectionProbeRuntimeStore();

        var env = BuildSolidEnv(new Vector3(0.5f, 0.5f, 1f));
        store.SetBaked(77UL, env);
        IReadOnlyList<ExtractedReflectionProbe> probes =
        [
            new ExtractedReflectionProbe(
                77UL,
                Vector3.Zero,
                Vector3.UnitX,
                Vector3.UnitY,
                Vector3.UnitZ,
                new Vector3(2f, 2f, 2f),
                0.25f,
                true,
                1f,
                0,
                Vector3.Zero,
                0u,
                null),
        ];

        var (_, count) = store.SyncAndPack(probes, session, pages, textures);
        Assert.Equal(1, count);

        // Clearing releases the GPU slot; must not throw even when TexturePages has no sRGB White page.
        var ex = Record.Exception(() => store.Clear(77UL));
        Assert.Null(ex);
    }

    [Fact]
    public void ClusterCuller_ComputeWorkChunkBudget_DoesNotOverflowAtIntMaxValue()
    {
        var budget = Icicle.Render.Cull.ClusterCuller.ComputeWorkChunkBudget(
            instanceCount: 2,
            primaryCapacity: int.MaxValue,
            extraCullClusters: 100);
        var expected = (int)(2L + ((long)int.MaxValue + 100L + 63L) / 64L);
        Assert.Equal(expected, budget);
    }

    private sealed class MemoryAssetSource(string id, string prefix, Dictionary<string, byte[]> files) : IAssetSource
    {
        public string Id { get; } = id;
        public string Prefix { get; } = prefix;
        public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default) =>
            files.TryGetValue(relativePath, out var data)
                ? Task.FromResult(data)
                : Task.FromException<byte[]>(new FileNotFoundException(relativePath));
    }
}
