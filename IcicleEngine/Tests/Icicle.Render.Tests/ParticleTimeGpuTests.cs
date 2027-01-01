using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Particles;
using Icicle.WebGpu.Native;

namespace Icicle.Render.Tests;

/// <summary>What a Particle System emits follows from its time, however many of its Steps were drawn.</summary>
[Collection("GpuTests")]
public sealed class ParticleTimeGpuTests
{
    /// <summary>60 a second that outlive the test, seven at once that do too, and nine at once that are gone after a quarter of a second.</summary>
    private const string Effect = """
        format = "icicle.vfx@1"
        [[emitters]]
        name = "steady"
        capacity = 128
        duration = 100.0
        looping = true
        [emitters.spawn]
        rate = 60.0
        [emitters.init]
        lifetime = [50.0, 50.0]
        [[emitters]]
        name = "burst"
        capacity = 64
        duration = 100.0
        looping = false
        [emitters.spawn]
        rate = 0.0
        [[emitters.spawn.bursts]]
        time = 0.0
        count = 7
        cycles = 1
        interval = 1.0
        [emitters.init]
        lifetime = [50.0, 50.0]
        [[emitters]]
        name = "short"
        capacity = 64
        duration = 100.0
        looping = false
        [emitters.spawn]
        rate = 0.0
        [[emitters.spawn.bursts]]
        time = 0.0
        count = 9
        cycles = 1
        interval = 1.0
        [emitters.init]
        lifetime = [0.25, 0.25]
        """;

    private sealed class Host(IGpu gpu) : IRenderHost
    {
        public bool SharedMemory => false;
        public bool Threads => false;
        public bool CanBlock => true;
        public int CoreBudget => 1;
        public IGpu Gpu => gpu;
        public string GpuBackend => "vulkan-llvmpipe";
    }

    private sealed class Stage(App app) : IAsyncDisposable
    {
        public App App => app;
        public Entity System { get; private set; }

        public static async Task<Stage> StartAsync(IGpu gpu, AppMode mode = AppMode.Play)
        {
            var app = App.Create(new AppOptions([InspectionPlugin.Instance, RenderPlugins.Default, ParticlePlugin.Plugin], Host: new Host(gpu), Mode: mode));
            await app.StartAsync();
            app.World.Spawn(new Transform(new(0f, 0f, 3f)), new Projection(), new Camera());
            app.Step(1.0 / 60);
            await app.World.Resource<ParticleRuntime>().ReadyAsync();
            app.Step(1.0 / 60);
            return new Stage(app);
        }

        public void Spawn() => System = app.World.Spawn(new Transform(), new ParticleSystem { Effect = app.Assets.Create("icicle.vfx:test/all.vfx", VfxAsset.ParseToml(Effect)), Seed = 1 });

        /// <summary>How many particles of each Emitter live.</summary>
        public async Task<(uint Steady, uint Burst, uint Short)> AliveAsync()
        {
            var stats = await app.Inspection.CreateDirectTransport().CallNodeAsync("particles.stats", new JsonObject { ["readback"] = true });
            var emitters = stats!["details"]![0]!["emitters"]!;
            uint Of(int emitter) => emitters[emitter]!["alive"]!.GetValue<uint>();
            return (Of(0), Of(1), Of(2));
        }

        public ValueTask DisposeAsync() => app.DisposeAsync();
    }

    [Fact]
    public async Task TwoStepsAndOnePictureEmitAsMuchAsTwoPictures()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        async Task<List<(uint, uint, uint)>> PlayAsync(int stepsForAPicture, int again = 0)
        {
            await using var stage = await Stage.StartAsync(gpu);
            var alive = new List<(uint, uint, uint)>();
            stage.Spawn();
            var test = again == 0 ? null : new SyncTest(stage.App, again);
            for (var step = 1; step <= 36; step++)
            {
                if (step == 19) stage.App.World.Send(new EmitParticles { System = stage.System, Emitter = "burst", Count = 5 });
                test?.BeforeStep();
                stage.App.Step(new StepPlan(1.0 / 60, step % stepsForAPicture == 0));
                Assert.Null(test?.AfterStep());
                if (step % 12 == 0) alive.Add(await stage.AliveAsync());
            }
            return alive;
        }

        var drawn = await PlayAsync(1);
        Assert.Equal([(12u, 7u, 9u), (24u, 12u, 0u), (36u, 12u, 0u)], drawn);
        Assert.Equal(drawn, await PlayAsync(2));
        Assert.Equal(drawn, await PlayAsync(3));
        // Nor does it count twice when the last four Steps are made again after each, to compare them.
        Assert.Equal(drawn, await PlayAsync(1, again: 4));
    }

    [Fact]
    public async Task APreviewThatWasStoppedGoesOnFromWhereItWas()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var stage = await Stage.StartAsync(gpu, AppMode.Edit);
        stage.Spawn();
        async Task PlayAsync(JsonObject how, int steps)
        {
            await stage.App.Inspection.CreateDirectTransport().CallNodeAsync("particles.preview", how);
            for (var step = 0; step < steps; step++) stage.App.Step(0.0);
        }

        await PlayAsync(new() { ["entity"] = stage.System.Raw, ["playing"] = true }, 12);
        Assert.Equal((12u, 7u, 9u), await stage.AliveAsync());
        await PlayAsync(new() { ["playing"] = false }, 6);
        Assert.Equal((12u, 7u, 9u), await stage.AliveAsync());
        // The nine are gone after 15 Steps that it has played.
        await PlayAsync(new() { ["playing"] = true }, 1);
        Assert.Equal((13u, 7u, 9u), await stage.AliveAsync());
        await PlayAsync(new() { ["playing"] = true }, 11);
        Assert.Equal((24u, 7u, 0u), await stage.AliveAsync());
    }

    [Fact]
    public async Task AGameHasOneEmitterOrAllOfThemEmitAtOnce()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var stage = await Stage.StartAsync(gpu);
        stage.Spawn();
        var world = stage.App.World;
        world.Set(stage.System, world.Get<ParticleSystem>(stage.System) with { Playing = false });
        stage.App.Step(1.0 / 60);
        Assert.Equal((0u, 0u, 0u), await stage.AliveAsync());

        world.Send(new EmitParticles { System = stage.System, Count = 3 });
        world.Send(new EmitParticles { System = stage.System, Emitter = "burst", Count = 2 });
        await stage.App.Inspection.CreateDirectTransport().CallNodeAsync("particles.burst", new JsonObject { ["entity"] = stage.System.Raw, ["emitter"] = "steady", ["count"] = 10 });
        stage.App.Step(1.0 / 60);
        Assert.Equal((13u, 5u, 3u), await stage.AliveAsync());
        stage.App.Step(1.0 / 60);
        Assert.Equal((13u, 5u, 3u), await stage.AliveAsync());
    }

    [Fact]
    public async Task AnEffectWhoseTimeIsSetBackEmitsAgainFromThere_AndOneThatStartsInTheMiddleEmitsNothingOfBefore()
    {
        using var gpu = NativeWebGpu.CreateNativeGpu(GpuAdapterPreference.Software);
        await using var stage = await Stage.StartAsync(gpu);
        stage.Spawn();
        var world = stage.App.World;
        for (var i = 0; i < 12; i++) stage.App.Step(1.0 / 60);
        world.Set(stage.System, world.Get<ParticleSystem>(stage.System) with { Time = 0f });
        for (var i = 0; i < 6; i++) stage.App.Step(1.0 / 60);
        Assert.Equal((18u, 14u), (await stage.AliveAsync()) is var (steady, burst, _) ? (steady, burst) : default);

        // As one that comes from a save.
        world.Despawn(stage.System);
        stage.Spawn();
        world.Set(stage.System, world.Get<ParticleSystem>(stage.System) with { Time = 30f, StepCount = 1800 });
        for (var i = 0; i < 6; i++) stage.App.Step(1.0 / 60);
        Assert.Equal((6u, 0u, 0u), await stage.AliveAsync());
    }
}
