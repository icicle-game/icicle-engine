using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Render.Extract;
using Icicle.Render.Materials;
using Icicle.Render.OpaqueGeometry;
using Icicle.Render.Pools;
using Icicle.Render.Textures;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

[Collection("RenderLlvmpipeGpu")]
public sealed class WorldStreamingResidencyGpuTests
{
    private sealed class TestGpuHost(IGpu gpu) : IRenderHost
    {
        public string Name => "test-gpu";
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 2;
        public IGpu Gpu { get; } = gpu;
        public string GpuBackend => "vulkan-llvmpipe";
    }

    private static async Task<JsonNode?> CallRpcAsync(App app, string methodId, JsonObject? parameters = null)
    {
        var entry = app.Registry.GetEntry(InspectionMethodDefinition.Kind, methodId)
            ?? throw new InvalidOperationException($"RPC method \"{methodId}\" is not registered.");
        return await entry.Value.InvokeAsync(parameters ?? new JsonObject(), new InspectionContext(app, new InspectionConnection()));
    }

    private static byte[] EncodeSolidWrapTexture256(byte r, byte g, byte b)
    {
        var levels = new List<byte[]>();
        for (var size = 256; size >= 1; size >>= 1)
        {
            var pixels = new byte[size * size * 4];
            for (var i = 0; i < pixels.Length; i += 4)
            {
                pixels[i] = r;
                pixels[i + 1] = g;
                pixels[i + 2] = b;
                pixels[i + 3] = 255;
            }
            levels.Add(pixels);
        }
        var tex = new BakedTexture
        {
            ColorSpace = TextureColorSpace.Srgb,
            Usage = TextureUsage.Wrap,
            Sampler = SamplerKind.LinearRepeat,
            SourceSize = (256, 256),
            Width = 256,
            Height = 256,
            Levels = levels,
        };
        return BakedTextureCodec.Encode(tex);
    }

    private static ulong SumTextureUsedBytes(JsonObject residency)
    {
        ulong total = 0;
        foreach (var node in residency["texturePages"]!.AsArray())
        {
            total += node!["bytes"]!["used"]!.GetValue<ulong>();
        }
        return total;
    }

    private static HashSet<string> ResidentAssetRefs(JsonObject residency)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        foreach (var node in residency["assets"]!.AsArray())
        {
            if (node!["placement"]!.GetValue<string>() == "resident")
                set.Add(node["asset"]!.GetValue<string>());
        }
        return set;
    }

    [Fact]
    public async Task StreamingInAndOutUpdatesGpuGeometryAndTextureResidencyWhileKeepingSharedTexturesResident()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var host = new TestGpuHost(gpu);

        var meshABytes = BakedMeshCodec.Encode(BakedMesh.FromMeshData(Primitives.CreateBox(1f, 1f, 1f)));
        var meshBBytes = BakedMeshCodec.Encode(BakedMesh.FromMeshData(Primitives.CreateSphere(0.75f, 16, 12)));
        var texUniqueABytes = EncodeSolidWrapTexture256(220, 40, 40);
        var texSharedBytes = EncodeSolidWrapTexture256(40, 180, 240);

        const string matAJson = """
            {
              "shadingModel": "icicle.pbr@1",
              "params": {
                "baseColorTexture": "icicle.texture:Assets/TexUniqueA.tex",
                "emissiveTexture": "icicle.texture:Assets/TexShared.tex"
              }
            }
            """;

        const string matBJson = """
            {
              "shadingModel": "icicle.pbr@1",
              "params": {
                "baseColorTexture": "icicle.texture:Assets/TexShared.tex"
              }
            }
            """;

        const string zoneAToml = """
            id = "zga1111111"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "icicle.MeshRenderer" = 1

            [[entities]]
            id = "mesh_a_0"

            [entities.components."icicle.Transform"]
            translation = [0.0, 0.0, 0.0]

            [entities.components."icicle.MeshRenderer"]
            mesh = "icicle.mesh:Assets/MeshA.mesh"
            material = "icicle.material:Assets/MatA.material"

            [[entities]]
            id = "mesh_a_1"

            [entities.components."icicle.Transform"]
            translation = [2.0, 0.0, 0.0]

            [entities.components."icicle.MeshRenderer"]
            mesh = "icicle.mesh:Assets/MeshA.mesh"
            material = "icicle.material:Assets/MatA.material"
            """;

        const string zoneBToml = """
            id = "zgb1111111"
            format = "icicle.scene@1"

            [components]
            "icicle.Transform" = 1
            "icicle.MeshRenderer" = 1

            [[entities]]
            id = "mesh_b_0"

            [entities.components."icicle.Transform"]
            translation = [0.0, 0.0, 0.0]

            [entities.components."icicle.MeshRenderer"]
            mesh = "icicle.mesh:Assets/MeshB.mesh"
            material = "icicle.material:Assets/MatB.material"
            """;

        var bakedSource = new MemoryAssetSource(
            "game.baked",
            new Dictionary<string, byte[]>(StringComparer.Ordinal)
            {
                ["Assets/MeshA.mesh"] = meshABytes,
                ["Assets/MeshB.mesh"] = meshBBytes,
                ["Assets/TexUniqueA.tex"] = texUniqueABytes,
                ["Assets/TexShared.tex"] = texSharedBytes,
                ["Assets/MatA.material"] = Encoding.UTF8.GetBytes(matAJson),
                ["Assets/MatB.material"] = Encoding.UTF8.GetBytes(matBJson),
                ["Assets/ZoneA.scene"] = Encoding.UTF8.GetBytes(zoneAToml),
                ["Assets/ZoneB.scene"] = Encoding.UTF8.GetBytes(zoneBToml),
            },
            isBaked: true);

        var contentPlugin = new PluginDefinition("game.streamgpu", register: [bakedSource]);

        await using var app = App.Create(new AppOptions(
            Plugins: [InspectionPlugin.Instance, RenderPlugins.Default, contentPlugin],
            Host: host));
        await app.StartAsync();
        await CallRpcAsync(app, "render.set_window_size", new JsonObject { ["width"] = 64, ["height"] = 64 });

        app.World.InsertResource(
            WorldStreamingResources.Config,
            ("enabled", true),
            ("maxConcurrentLoads", 4u),
            ("maxSpawnEntitiesPerStep", 64u),
            ("maxDespawnEntitiesPerStep", 1u),
            ("editModeStream", false));

        // Camera for rendering + explicit StreamingSource positioned far from ZoneA initially.
        var cam = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 5f })),
            CameraComponents.Projection.Init(("kind", "perspective"), ("fovY", MathF.PI / 4f), ("near", 0.1f), ("far", 200f)),
            CameraComponents.Camera.Init(("path", "icicle.forwardPlus")));
        _ = cam;

        var source = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { -500f, 0f, 0f })),
            WorldStreamingComponents.StreamingSource.Init());

        var zoneA = app.World.Spawn(
            CoreComponents.SceneId.Init("zone_a"),
            CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:Assets/ZoneA.scene"),
                ("loadRadius", 15f),
                ("unloadRadius", 25f),
                ("cascadeRelease", true)));

        var zoneB = app.World.Spawn(
            CoreComponents.SceneId.Init("zone_b"),
            CoreComponents.Transform.Init(("translation", new[] { 50f, 0f, 0f })),
            VolumeComponents.Volume.Init(),
            WorldStreamingComponents.SubScene.Init(
                ("scene", "icicle.scene:Assets/ZoneB.scene"),
                ("loadRadius", 60f),
                ("unloadRadius", 80f),
                ("cascadeRelease", true)));

        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");

        var baseRes = (await CallRpcAsync(app, "render.residency"))!.AsObject();
        var baseGeomUsed = baseRes["geometry"]!["bytes"]!["used"]!.GetValue<ulong>();
        var baseTexUsed = SumTextureUsedBytes(baseRes);
        Assert.Equal("unloaded", app.World.Get(zoneA, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("unloaded", app.World.Get(zoneB, WorldStreamingComponents.SubSceneState)!["state"]);

        // Move StreamingSource to (0, 0, 0): inside BOTH ZoneA (dist=0 <= 15) and ZoneB (dist=49 <= 60).
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 0f, 0f, 0f })));
        for (var i = 0; i < 5; i++)
        {
            app.Step(1.0 / 60.0);
            await app.Assets.SettledAsync();
        }
        await CallRpcAsync(app, "render.ready");

        Assert.Equal("loaded", app.World.Get(zoneA, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(zoneB, WorldStreamingComponents.SubSceneState)!["state"]);

        var loadedRes = (await CallRpcAsync(app, "render.residency"))!.AsObject();
        var loadedGeomUsed = loadedRes["geometry"]!["bytes"]!["used"]!.GetValue<ulong>();
        var loadedTexUsed = SumTextureUsedBytes(loadedRes);
        var loadedResident = ResidentAssetRefs(loadedRes);

        Assert.True(loadedGeomUsed > baseGeomUsed, $"Expected geometry usage to grow: {loadedGeomUsed} > {baseGeomUsed}");
        Assert.True(loadedTexUsed > baseTexUsed, $"Expected texture usage to grow: {loadedTexUsed} > {baseTexUsed}");
        Assert.Contains("icicle.mesh:Assets/MeshA.mesh", loadedResident);
        Assert.Contains("icicle.mesh:Assets/MeshB.mesh", loadedResident);
        Assert.Contains("icicle.texture:Assets/TexUniqueA.tex", loadedResident);
        Assert.Contains("icicle.texture:Assets/TexShared.tex", loadedResident);

        // Move StreamingSource to (50, 0, 0): outside ZoneA's unloadRadius=25, inside ZoneB!
        // With maxDespawnEntitiesPerStep=1, ZoneA's 2 entities despawn over 2 Steps, then CascadeRelease frees GPU pools on the next Step.
        app.World.Insert(source, CoreComponents.Transform.Init(("translation", new[] { 50f, 0f, 0f })));
        app.Step(1.0 / 60.0);
        Assert.Equal("unloading", app.World.Get(zoneA, WorldStreamingComponents.SubSceneState)!["state"]);
        app.Step(1.0 / 60.0);
        Assert.Equal("unloaded", app.World.Get(zoneA, WorldStreamingComponents.SubSceneState)!["state"]);
        Assert.Equal("loaded", app.World.Get(zoneB, WorldStreamingComponents.SubSceneState)!["state"]);

        // Commit queued CascadeRelease in ApplyLoadsSystem + AssetResidency.BeginFrame on next Step.
        app.Step(1.0 / 60.0);
        await CallRpcAsync(app, "render.ready");

        var afterRes = (await CallRpcAsync(app, "render.residency"))!.AsObject();
        var afterGeomUsed = afterRes["geometry"]!["bytes"]!["used"]!.GetValue<ulong>();
        var afterTexUsed = SumTextureUsedBytes(afterRes);
        var afterResident = ResidentAssetRefs(afterRes);

        Assert.True(afterGeomUsed < loadedGeomUsed, $"Expected GeometryPool usage to shrink after CascadeRelease: {afterGeomUsed} < {loadedGeomUsed}");
        Assert.True(afterTexUsed < loadedTexUsed, $"Expected TexturePages usage to shrink after CascadeRelease: {afterTexUsed} < {loadedTexUsed}");
        Assert.DoesNotContain("icicle.mesh:Assets/MeshA.mesh", afterResident);
        Assert.DoesNotContain("icicle.material:Assets/MatA.material", afterResident);
        Assert.DoesNotContain("icicle.texture:Assets/TexUniqueA.tex", afterResident);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.mesh:Assets/MeshA.mesh")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.material:Assets/MatA.material")!.State);
        Assert.Equal(AssetState.Released, app.Assets.GetInfo("icicle.texture:Assets/TexUniqueA.tex")!.State);

        // ZoneB's mesh, material, and SHARED texture MUST stay resident on GPU!
        Assert.Contains("icicle.mesh:Assets/MeshB.mesh", afterResident);
        Assert.Contains("icicle.material:Assets/MatB.material", afterResident);
        Assert.Contains("icicle.texture:Assets/TexShared.tex", afterResident);
        Assert.Equal(AssetState.Ready, app.Assets.GetInfo("icicle.texture:Assets/TexShared.tex")!.State);
    }
}
