using System.Numerics;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

public sealed class FollowCameraTests
{
    private static async Task<App> Start(ExecutorMode executor = ExecutorMode.Single, SystemDefinition? more = null)
    {
        var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, JoltPhysicsPlugin.Instance, new PluginDefinition("test", register: more is null ? [] : [more])],
            Host: new MultithreadedHost(coreBudget: 2), ExecutorMode: executor));
        await app.StartAsync();
        return app;
    }

    private static Entity At(World world, float x, float y = 0f, float z = 0f) => world.Spawn(new Transform(new Vector3(x, y, z)));
    private static Transform Of(World world, Entity entity) => world.Get<Transform>(entity);

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(144)]
    public async Task HalfATurnKeepsItsDistanceAndTakesTheSameTimeAtEveryRate(int steps)
    {
        await using var app = await Start();
        var w = app.World;
        var camera = w.Spawn(new FollowCamera { Target = At(w, 0f), Distance = 4f, HalfLife = 0.5f });
        app.Step(0.01);
        Assert.Equal(new Vector3(0f, 0f, 4f), Of(w, camera).Translation);
        w.Set(camera, w.Get<FollowCamera>(camera) with { Yaw = MathF.PI });
        for (var i = 0; i < steps; i++)
        {
            app.Step(0.5 / steps);
            Assert.Equal(4f, Of(w, camera).Translation.Length(), .001f);
        }
        Assert.Equal(4f, MathF.Abs(Of(w, camera).Translation.X), .001f);
        Assert.Equal(0f, Of(w, camera).Translation.Z, .001f);
    }

    [Theory]
    [InlineData(ExecutorMode.Single)]
    [InlineData(ExecutorMode.Parallel)]
    public async Task ItComesCloserForWhatIsInTheWayButNotForItsTarget(ExecutorMode executor)
    {
        await using var app = await Start(executor);
        var w = app.World;
        var player = w.Spawn(new Transform(), new RigidBody { Kind = RigidBodyKind.Static }, new Collider { Shape = ColliderShapeKind.Sphere, Radius = 0.5f });
        Entity Wall(float x, float z, float width, float depth) => w.Spawn(
            new Transform(new Vector3(x, 0f, z)), new RigidBody { Kind = RigidBodyKind.Static },
            new Collider { Shape = ColliderShapeKind.Box, HalfExtents = new Vector3(width, 3f, depth) });
        var wall = Wall(0f, 2f, 3f, .25f);
        Wall(-.55f, 2f, .25f, 4f);
        Wall(.55f, 2f, .25f, 4f);
        var camera = w.Spawn(new FollowCamera { Target = player });
        float Away() => Of(w, camera).Translation.Z;
        app.Step(1.0 / 60);
        Assert.True(w.Get<FollowCameraState>(camera).Obstructed);
        Assert.InRange(Away(), 1.47f, 1.53f);
        Assert.Equal(Away(), w.Get<GlobalTransform>(camera).Translation.Z);

        var before = Of(w, camera);
        app.Clock.Paused = true;
        w.Despawn(wall);
        app.Step(3);
        Assert.Equal(before, Of(w, camera));
        app.Clock.Paused = false;
        app.Step(1.0 / 30);
        Assert.False(w.Get<FollowCameraState>(camera).Obstructed);
        Assert.InRange(Away(), 1.51f, 4.99f);

        w.Set(camera, w.Get<FollowCamera>(camera) with { Jumps = true });
        app.Step(1.0 / 30);
        Assert.Equal(5f, Away(), .001f);
        Assert.False(w.Get<FollowCamera>(camera).Jumps);

        // It glides to another target, and stays where it is when that is gone.
        var other = At(w, .1f);
        var previous = 0f;
        for (var i = 0; i < 4; i++)
        {
            w.Set(camera, w.Get<FollowCamera>(camera) with { Target = other, Layers = 0 });
            app.Step(1.0 / 60);
            Assert.InRange(Of(w, camera).Translation.X, previous + .001f, .099f);
            previous = Of(w, camera).Translation.X;
        }
        before = Of(w, camera);
        w.Despawn(other);
        app.Step(1.0 / 60);
        Assert.False(w.Get<FollowCameraState>(camera).HasTarget);
        Assert.Equal(before, Of(w, camera));
    }

    [Fact]
    public async Task TheCameraSaysThatItJumpedOnlyWhenItDid()
    {
        await using var app = await Start();
        var w = app.World;
        var (first, second) = (At(w, 0f), At(w, 50f));
        var camera = w.Spawn(new FollowCamera { Target = first });
        uint Cuts() => w.TryGet(camera, out CameraShown shown) ? shown.Cut : 0;
        void Steps(int n) { for (var i = 0; i < n; i++) app.Step(1.0 / 60); }

        Steps(3);
        Assert.Equal(1u, Cuts());
        w.Set(camera, w.Get<FollowCamera>(camera) with { Target = second });
        Steps(3);
        Assert.Equal(1u, Cuts());
        w.Set(camera, w.Get<FollowCamera>(camera) with { Jumps = true });
        Assert.Equal(1u, Cuts());
        Steps(3);
        Assert.Equal(2u, Cuts());
        Assert.Equal(50f, w.Get<GlobalTransform>(camera).Translation.X, .001f);
    }

    [Fact]
    public async Task WhatTheGameAsksOfItGoesBackWithTheSteps()
    {
        Entity one = default, two = default, first = default, second = default;
        var turns = SystemDefinition.Define("test.turns", on: CoreSchedules.Update, run: (World world) =>
        {
            void Ask(Entity camera, FollowCamera how) => world.Insert(camera, how);
            switch (world.GetResource(CoreResources.Time).Frame)
            {
                case 2: Ask(one, new FollowCamera { Target = first, Yaw = 1f }); break;
                case 4: Ask(two, new FollowCamera { Target = second, Pitch = 1f }); break;
                case 12:
                    Ask(one, new FollowCamera { Target = second, Distance = 9f, Pitch = 0.5f });
                    Ask(two, new FollowCamera { Target = first, Distance = 3f, Yaw = 2f });
                    break;
                case 14: world.Set(two, world.Get<FollowCamera>(two) with { Jumps = true }); break;
            }
        });
        await using var app = await Start(more: turns);
        var w = app.World;
        (one, two, first, second) = (At(w, 0f), At(w, 0f), At(w, 0f), At(w, 50f));
        List<StepImage> images = [app.Capture()];
        List<object> shown = [];
        object Shown() => (Of(w, one), Of(w, two), WorldHasher.Compute(w).Hash);
        for (var i = 0; i < 20; i++)
        {
            app.Step(1.0 / 60);
            images.Add(app.Capture());
            shown.Add(Shown());
        }
        Assert.Equal(shown.Count, shown.Distinct().Count());
        // The one that jumped is where it is to be, and the other one is on its way.
        Assert.Equal(3f, Of(w, two).Translation.Length(), .001f);
        Assert.InRange(Of(w, one).Translation.X, 1f, 49f);

        foreach (var back in new[] { 0, 3, 11, 13, 18 })
        {
            app.GoBack(images[back]);
            if (back > 0) Assert.Equal(shown[back - 1], Shown());
            for (var i = back; i < 20; i++)
            {
                app.Step(1.0 / 60);
                Assert.Equal(shown[i], Shown());
            }
        }

        // What was asked in a Step that was given up on the way is not asked in the one that takes its place.
        app.GoBack(images[8]);
        w.Set(one, w.Get<FollowCamera>(one) with { Distance = 2f, Jumps = true });
        app.GoBack(images[8]);
        app.Step(1.0 / 60);
        Assert.Equal(shown[8], Shown());
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(144)]
    public async Task ItGoesAsFarInASecondAtEveryRateAndLooksAtItsTarget(int rate)
    {
        await using var app = await Start();
        var w = app.World;
        var target = At(w, 0f);
        var camera = w.Spawn(new FollowCamera { Target = target, Distance = 4f, HalfLife = .5f });
        app.Step(1.0 / rate);
        Assert.Equal(new Vector3(0f, 0f, 4f), Of(w, camera).Translation);
        w.Set(target, new Transform(new Vector3(12f, 0f, 0f)));
        for (var i = 0; i < rate; i++) app.Step(1.0 / rate);
        Assert.Equal(9f, Of(w, camera).Translation.X, .001f);

        w.Set(target, new Transform());
        w.Set(camera, w.Get<FollowCamera>(camera) with { Yaw = MathF.PI / 2f, Pitch = .35f, Jumps = true });
        app.Step(1.0 / rate);
        var turned = Of(w, camera);
        Assert.True(turned.Translation is { X: > 3f, Y: > 1f });
        Assert.True(Vector3.Distance(Vector3.Transform(-Vector3.UnitZ, turned.Rotation), -Vector3.Normalize(turned.Translation)) < .0001f);
    }

    [Fact]
    public async Task OneThatCannotFollowIsToldOf()
    {
        await using var app = await Start();
        var w = app.World;
        var target = At(w, 0f);
        var camera = w.Spawn(new FollowCamera { Target = target });
        string Told()
        {
            var message = Assert.Throws<InvalidOperationException>(() => app.Step(1.0 / 60)).Message;
            Assert.Contains($"icicle.FollowCamera on {camera} ", message);
            return message;
        }
        w.Set(camera, new FollowCamera { Target = target, Radius = float.NaN });
        Assert.Contains("a number that cannot be", Told());
        w.Set(camera, new FollowCamera { Target = camera });
        Assert.Contains("follows itself", Told());
        w.Set(camera, new FollowCamera { Target = target });
        w.Insert(camera, new ChildOf(At(w, 1f)));
        Assert.Contains("must be a root Entity", Told());
    }
}
