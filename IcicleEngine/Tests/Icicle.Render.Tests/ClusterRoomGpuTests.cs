using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Render.Deferred;
using Icicle.Render.ForwardPlus;
using Icicle.Render.Materials;
using Icicle.Render.Pools;

namespace Icicle.Render.Tests;

/// <summary>What is drawn where the device allows a picture no more visible clusters.</summary>
public sealed class ClusterRoomGpuTests
{
    private const int BytesOfAnEntry = 8;

    /// <summary>A stage for balls of one mesh, which all have as many clusters.</summary>
    private sealed class Balls(ScreenSpaceStage stage) : IAsyncDisposable
    {
        private readonly uint _mesh = stage.App.Assets.Create("icicle.mesh:#ball", BakedMesh.FromMeshData(Primitives.CreateSphere(0.5f, 48, 32)));
        private readonly uint _red = stage.App.Assets.Create("icicle.material:#red", Look(AlphaMode.Opaque));
        private readonly uint _glass = stage.App.Assets.Create("icicle.material:#glass", Look(AlphaMode.Blend));
        private int _count;

        public ScreenSpaceStage Stage => stage;
        public InstancePool Instances => stage.App.World.GetObjectResource<MeshExtractTarget>(MeshRendererComponents.MeshExtract)!.Instances;
        public LogRecord[] Warnings => [.. stage.App.Log.Read().Records.Where(static record => record.Level >= LogLevel.Warn)];

        /// <summary>The clusters of a ball.</summary>
        public int Clusters => (int)Instances.Words[17];

        public static async Task<Balls> StartAsync(string path, uint squares, int count)
        {
            var balls = new Balls(await ScreenSpaceStage.SunlitAsync(path, new(0.3f, 1f, 0.5f), ("shadowCascades", squares)));
            balls.Stage.LookFrom(new(0f, 2f, 9f), Vector3.Zero);
            for (var i = 0; i < count; i++) balls.Add();
            await balls.Stage.ShootAsync();
            Assert.True(balls.Clusters > 20, $"{balls.Clusters} clusters in a ball");
            return balls;
        }

        private static MaterialData Look(AlphaMode alpha) => MaterialData.Create(
            BuiltInShadingModels.Pbr, new Dictionary<string, JsonNode?>(StringComparer.Ordinal) { ["baseColorFactor"] = new JsonArray(1.0, 0.1, 0.1, 0.5) }, new() { AlphaMode = alpha });

        public Entity Add(bool glass = false)
        {
            var at = new[] { _count % 5 * 1.1f - 2.2f, _count / 5 * 1.1f - 1.1f, 0f };
            _count++;
            return stage.App.World.Spawn(
                CoreComponents.Transform.Init(("translation", at)), MeshRendererComponents.MeshRenderer.Init(("mesh", _mesh), ("material", glass ? _glass : _red)));
        }

        public void MakeGlassOpaque() => stage.App.Assets.Create("icicle.material:#glass", Look(AlphaMode.Opaque));

        public void SetShadowSquares(uint squares) =>
            stage.App.World.Insert(stage.Sun, LightingComponents.DirectionalLight.Init(("intensity", 2f), ("castShadows", 1u), ("shadowCascades", squares)));

        /// <summary>Lets the device allow exactly what that many balls take in so many lists.</summary>
        public void Allow(int balls, int lists)
        {
            var bytes = (ulong)(balls * Clusters * lists * BytesOfAnEntry);
            stage.Limits = new() { MaxStorageBufferBindingSize = bytes, MaxBufferSize = bytes };
        }

        public ValueTask DisposeAsync() => stage.DisposeAsync();
    }

    /// <summary>A list for the prepass, one for what its second half reveals, one for each square of the sun's shadow, and with Forward+ one for the colors. Glass is in none.</summary>
    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, 1u, 4)]
    [InlineData(ForwardPlusRenderer.PathId, 4u, 7)]
    [InlineData(DeferredRenderer.PathId, 1u, 3)]
    [InlineData(DeferredRenderer.PathId, 4u, 6)]
    public async Task EverythingIsDrawnThatTheListsInUseHaveRoomFor(string path, uint squares, int lists)
    {
        await using var balls = await Balls.StartAsync(path, squares, count: 8);
        balls.Allow(9, lists);
        balls.Add();
        balls.Add(glass: true);
        await balls.Stage.ShootAsync();
        Assert.Empty(balls.Instances.Refused);
        Assert.Empty(balls.Warnings);

        var last = balls.Add();
        await balls.Stage.ShootAsync();
        Assert.Equal(last, Assert.Single(balls.Instances.Refused).Key.Entity);
        Assert.Contains($"The Visible Clusters buffer needs {10 * balls.Clusters * lists * BytesOfAnEntry} bytes", Assert.Single(balls.Warnings).Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(ForwardPlusRenderer.PathId, 4)]
    [InlineData(DeferredRenderer.PathId, 3)]
    public async Task MoreSquaresOfTheSunsShadowLeaveOutWhatHasNoRoomAndFewerBringItBack(string path, int lists)
    {
        await using var balls = await Balls.StartAsync(path, squares: 1u, count: 8);
        var all = await balls.Stage.ShootAsync();
        balls.Allow(8, lists);
        balls.SetShadowSquares(4u);
        var some = await balls.Stage.ShootAsync();
        Assert.Equal(4, balls.Instances.Refused.Count);
        Assert.Equal(4, Assert.Single(balls.Warnings).Data!["entities"]!.AsArray().Count);
        Assert.NotEqual(all.Pixels, some.Pixels);

        balls.SetShadowSquares(1u);
        Assert.Equal(all.Pixels, (await balls.Stage.ShootAsync()).Pixels);
        Assert.Empty(balls.Instances.Refused);
        Assert.Single(balls.Warnings);
    }

    [Fact]
    public async Task GlassThatBecomesOpaqueTakesRoom()
    {
        await using var balls = await Balls.StartAsync(ForwardPlusRenderer.PathId, squares: 1u, count: 8);
        balls.Add(glass: true);
        await balls.Stage.ShootAsync();
        balls.Allow(8, 4);
        balls.MakeGlassOpaque();
        await balls.Stage.ShootAsync();
        Assert.Single(balls.Instances.Refused);
        Assert.Single(balls.Warnings);
    }

    /// <summary>A mesh that is loaded anew may have more clusters in as many sections, and keeps its slots then.</summary>
    [Fact]
    public async Task AnOwnerWhoseMeshChangesIsCountedAnew()
    {
        await using var balls = await Balls.StartAsync(ForwardPlusRenderer.PathId, squares: 1u, count: 1);
        var (instances, red) = (balls.Instances, balls.Instances.Words[18]);
        var limit = (ulong)(20_000 * 4 * BytesOfAnEntry);
        balls.Stage.Limits = new() { MaxStorageBufferBindingSize = limit, MaxBufferSize = limit };
        bool Place(Entity owner, int clusters)
        {
            var mesh = new ResolvedMesh(ResidentMesh.Of(1f, new GeometryMeshSection(0, clusters, clusters)), [red]);
            if (!instances.Reserve(owner, mesh)) return false;
            instances.Place(owner, 0, mesh, ViewMath.Identity3x4);
            return true;
        }
        var (one, other) = (new Entity(1000), new Entity(1001));
        Assert.True(Place(one, 10_000));
        Assert.False(Place(other, 10_000));
        Assert.True(Place(one, 5_000));
        Assert.True(Place(other, 10_000));
        var slots = instances.SlotsOf(one);
        Assert.True(Place(one, 9_000));
        Assert.Equal(slots, instances.SlotsOf(one));
        Assert.False(Place(one, 10_000));
        Assert.Null(instances.SlotsOf(one));
        instances.Free(other);
        Assert.True(Place(one, 10_000));
        Assert.Empty(instances.Refused);
    }
}
