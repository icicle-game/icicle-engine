using System.Numerics;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Nature;
using Icicle.Particles;
using Icicle.Render.Materials;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

/// <summary>What is kept beside the World, in a game that goes back over its Steps and makes them again, as one for several players does.</summary>
public sealed class WentBackTests
{
    private const double Dt = 1.0 / 60;

    /// <summary>An App of which each Step first does what <c>act</c> does to the World, as a System of the game.</summary>
    private sealed class Game
    {
        private Action<World>? _act;
        public App App { get; }
        public Retakes Retakes { get; private set; } = null!;

        public Game(IHost host, params PluginRef[] plugins) =>
            App = App.Create(new AppOptions([.. plugins, new PluginDefinition("test", register: [SystemDefinition.Define("test.act", on: CoreSchedules.Update, run: (World world) => _act?.Invoke(world))])], Host: host));

        public async Task StartAsync()
        {
            await App.StartAsync();
            Retakes = App.GoOver(8, static _ => false, static _ => false);
        }

        /// <summary>Null when the guess came to nothing, which has gone back then.</summary>
        public StepImage? Make(Take take, Action<World>? act = null)
        {
            var before = Retakes.Capture(null);
            _act = act;
            if (Retakes.Step(Dt, draw: true, take)) return before;
            Retakes.GoBack(before, isLate: false);
            return null;
        }
    }

    private static int CountOf<T>(World world) where T : unmanaged, IComponent<T>
    {
        var count = 0;
        foreach (var _ in Query<T>.In(world)) count++;
        return count;
    }

    [Fact]
    public async Task TheTilesOfAGroundFollowItWhenAStepIsMadeAgain()
    {
        var game = new Game(new MinimalCpuHost(), TransformPlugin.Instance, VisibilityPlugin.Plugin, RenderAssetsPlugin.Plugin, MeshRendererPlugin.Plugin, TerrainPlugin.Instance);
        await using var app = game.App;
        await game.StartAsync();
        var (hills, stone) = (app.Assets.Create("icicle.terrain:#hills", new TerrainField(128)), app.Assets.Create("icicle.material:#stone", MaterialData.Create(BuiltInShadingModels.Pbr, new Dictionary<string, System.Text.Json.Nodes.JsonNode?>())));
        var ground = app.World.Spawn(new Transform(), new Terrain { Heights = hills });
        for (var i = 0; i < 3; i++) game.Make(Take.Final);
        bool IsAllOf(uint material)
        {
            foreach (var (_, renderer) in Query<TerrainTile, MeshRenderer>.In(app.World)) if (renderer.Material != material) return false;
            return CountOf<TerrainTile>(app.World) == 4;
        }

        // The game paints it anew a Step later than was guessed.
        void Paint(World world) => world.Set(ground, new Terrain { Heights = hills, Material = stone });
        var before = game.Make(Take.Guess, Paint);
        for (var i = 0; i < 3; i++) Assert.NotNull(game.Make(Take.Guess));
        Assert.True(IsAllOf(stone));
        game.Retakes.GoBack(before!);
        game.Make(Take.Again);
        Assert.True(IsAllOf(0u));
        game.Make(Take.Again, Paint);
        for (var i = 0; i < 2; i++) game.Make(Take.Again);
        Assert.True(IsAllOf(stone));

        // Back to where it is painted and its tiles are not yet.
        game.Make(Take.Guess, world => world.Set(ground, new Terrain { Heights = hills }));
        before = game.Make(Take.Guess);
        Assert.True(IsAllOf(0u));
        game.Retakes.GoBack(before!);
        Assert.True(IsAllOf(stone));
        game.Make(Take.Again);
        Assert.True(IsAllOf(0u));

        // Its meshes go for good, so nobody guesses that.
        int Meshes() => app.Assets.GetEntries("icicle.mesh").Count(static mesh => mesh.State == AssetState.Ready);
        Assert.NotNull(game.Make(Take.Guess, world => world.Despawn(ground)));
        for (var i = 0; i < 2; i++) Assert.Null(game.Make(Take.Guess));
        game.Make(Take.Final);
        Assert.Equal((0, 4), (CountOf<TerrainTile>(app.World), Meshes()));
        game.Make(Take.Final);
        Assert.Equal(0, Meshes());

        // Nor does anybody guess new ones.
        Assert.NotNull(game.Make(Take.Guess, world => world.Spawn(new Transform(), new Terrain { Heights = hills })));
        Assert.Null(game.Make(Take.Guess));
        for (var i = 0; i < 2; i++) game.Make(Take.Final);
        Assert.Equal((4, 4), (CountOf<TerrainTile>(app.World), Meshes()));
    }

    [Fact]
    public async Task TheTrunksOfPlantsFollowTheirGroundWhenAStepIsMadeAgain()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var game = new Game(new TestGpuHost(gpu), RenderPlugins.Default, TerrainPlugin.Instance, PlantsPlugin.Instance);
        await using var app = game.App;
        await game.StartAsync();
        var tree = new PlantKind { Name = "Trees", Shape = PlantShape.Tree, PerSquareMeter = 0.05f, Trunk = new(0.2f, 3f) };
        var ground = app.World.Spawn(new Transform(), new Terrain { Heights = app.Assets.Create("icicle.terrain:#hills", new TerrainField(64)) },
            new Plants { Paint = app.Assets.Create("icicle.plants:#one", new PlantField(64, [tree]).Paint(0, Vector2.Zero, 12f, 1f)) });
        for (var i = 0; i < 4; i++) game.Make(Take.Final);
        var trees = CountOf<PlantTrunk>(app.World);
        Assert.InRange(trees, 5, 100);
        float Height()
        {
            foreach (var (_, at) in Query<PlantTrunk, Transform>.In(app.World)) return at.Translation.Y;
            return float.NaN;
        }

        void Lift(World world) => world.Set(ground, new Transform(new Vector3(0f, 5f, 0f)));
        var before = game.Make(Take.Guess, Lift);
        for (var i = 0; i < 3; i++) Assert.NotNull(game.Make(Take.Guess));
        Assert.Equal((trees, 5f), (CountOf<PlantTrunk>(app.World), Height()));
        game.Retakes.GoBack(before!);
        game.Make(Take.Again);
        game.Make(Take.Again);
        Assert.Equal((trees, 0f), (CountOf<PlantTrunk>(app.World), Height()));
        game.Make(Take.Again, Lift);
        game.Make(Take.Again);
        Assert.Equal((trees, 5f), (CountOf<PlantTrunk>(app.World), Height()));
    }

    [Fact]
    public async Task ABurstOfParticlesIsSeenOnceWhicheverStepItCameIn()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        var game = new Game(new TestGpuHost(gpu), RenderPlugins.Default, ParticlePlugin.Plugin);
        await using var app = game.App;
        await game.StartAsync();
        var sparks = app.Assets.Create("icicle.vfx:sparks", VfxAsset.ParseToml("""
            format = "icicle.vfx@1"
            [[emitters]]
            name = "spark"
            capacity = 64
            duration = 5.0
            looping = false
            [emitters.spawn]
            rate = 0.0
            [[emitters.spawn.bursts]]
            time = 0.0
            count = 7
            cycles = 1
            interval = 1.0
            [emitters.shape]
            kind = "point"
            """));
        app.World.Spawn(new Transform(new Vector3(0f, 0f, 3f)), new Projection(), new Camera());
        var runtime = app.World.GetObjectResource<ParticleRuntime>(ParticleRuntime.Resource)!;
        for (var i = 0; i < 3; i++) game.Make(Take.Final);
        var seen = 0;
        StepImage Make(Take take, Action<World>? act = null)
        {
            var before = game.Make(take, act)!;
            if (!take.HasFlag(Take.Again)) seen += runtime.SpawnedLastStep;
            return before;
        }

        void Explode(World world) => world.Spawn(new Transform(), ParticlePlugin.ParticleSystem.Init(("effect", sparks), ("seed", 1u)));
        // One that nobody had guessed comes with the next picture.
        var before = Make(Take.Guess);
        for (var i = 0; i < 4; i++) Make(Take.Guess);
        game.Retakes.GoBack(before);
        for (var i = 0; i < 5; i++) Make(Take.Again, i == 1 ? Explode : null);
        Assert.Equal(0, seen);
        for (var i = 0; i < 5; i++) Make(Take.Final);
        Assert.Equal(7, seen);

        // One that came a little earlier or later than was guessed does not burst again.
        foreach (var at in new[] { 0, 3 })
        {
            seen = 0;
            before = Make(Take.Guess);
            Make(Take.Guess, Explode);
            for (var i = 0; i < 4; i++) Make(Take.Guess);
            game.Retakes.GoBack(before);
            for (var i = 0; i < 6; i++) Make(Take.Again, i == at ? Explode : null);
            for (var i = 0; i < 5; i++) Make(Take.Final);
            Assert.Equal(7, seen);
        }
    }

    private class MinimalCpuHost : IHost
    {
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 1;
    }

    private sealed class TestGpuHost(IGpu gpu) : MinimalCpuHost, IRenderHost
    {
        public IGpu Gpu { get; } = gpu;
        public string GpuBackend => "vulkan-llvmpipe";
    }
}
