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
}
