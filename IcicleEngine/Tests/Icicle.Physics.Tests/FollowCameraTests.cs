using System.Numerics;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

public sealed class FollowCameraTests
{
    private static ComponentInit At(float x, float y, float z) =>
        CoreComponents.Transform.Init(new Transform { Translation = new(x, y, z) });

    [Theory]
    [InlineData(1)]
    [InlineData(30)]
    [InlineData(144)]
    public void HalfTurnKeepsClearanceAndFollowsTheOrbit(int steps)
    {
        var rig = new FollowCamera();
        var start = new CameraOrbit(4, HalfLife: .5f);
        rig.Update(Vector3.Zero, start, .01);
        for (int i = 0; i < steps; i++)
        {
            var pose = rig.Update(Vector3.Zero, start with { Yaw = MathF.PI }, .5 / steps);
            Assert.Equal(4f, pose.Translation.Length(), .001f);
        }
        Assert.Equal(4f, Math.Abs(rig.Pose.Translation.X), .001f);
        Assert.Equal(0f, rig.Pose.Translation.Z, .001f);
    }

    [Theory]
    [InlineData(ExecutorMode.Single)]
    [InlineData(ExecutorMode.Parallel)]
    public async Task CameraRunsAfterPhysicsExcludesTargetAndKeepsClearanceInNarrowPassages(ExecutorMode executor)
    {
        var rig = new FollowCamera();
        await using var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, JoltPhysicsPlugin.Instance,
                new PluginDefinition("game.view", register: [rig.System("game.follow")])],
            Host: new MultithreadedHost(coreBudget: 2), ExecutorMode: executor));
        await app.StartAsync();
        var w = app.World;
        var camera = w.Spawn(At(0, 0, 0));
        var player = w.Spawn(At(0, 0, 0), PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", .5f)));
        Entity Wall(float x, float z, float width, float depth) =>
            w.Spawn(At(x, 0, z), PhysicsComponents.RigidBody.Init(("kind", "static")),
                PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", new[] { width, 3f, depth })));
        var wall = Wall(0, 2f, 3, .25f);
        Wall(-.55f, 2, .25f, 4);
        Wall(.55f, 2, .25f, 4);
        rig.Follow(camera, player, new CameraOrbit(5, Radius: .2f, Clearance: .05f));
        app.Step(1d / 60);
        Assert.True(rig.Obstructed);
        Assert.InRange(rig.Pose.Translation.Z, 1.47f, 1.53f);
        var matrix = (float[])w.Get(camera, CoreComponents.GlobalTransform)!["matrix"]!;
        Assert.Equal(rig.Pose.Translation.Z, matrix[11]);
        var before = rig.Pose;
        app.Clock.Paused = true;
        w.Despawn(wall);
        app.Step(3);
        Assert.Equal(before, rig.Pose);
        app.Clock.Paused = false;
        app.Step(1d / 30);
        Assert.False(rig.Obstructed);
        Assert.InRange(rig.Pose.Translation.Z, 1.51f, 4.99f);
        rig.Teleport();
        app.Step(1d / 30);
        Assert.Equal(5f, rig.Pose.Translation.Z, .001f);
        var other = w.Spawn(At(.1f, 0, 0));
        var previous = 0f;
        for (var i = 0; i < 4; i++)
        {
            rig.Follow(camera, other, new CameraOrbit(5, Layers: 0));
            app.Step(1d / 60);
            Assert.InRange(rig.Pose.Translation.X, previous + .001f, .099f);
            previous = rig.Pose.Translation.X;
        }
        w.Despawn(other);
        app.Step(1d / 60);
        Assert.False(rig.HasTarget);
        Assert.Equal(5f, rig.Pose.Translation.Z, .001f);
    }

    [Fact]
    public async Task TheCameraSaysThatItJumpedOnlyWhenItDid()
    {
        var rig = new FollowCamera();
        await using var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, JoltPhysicsPlugin.Instance,
                new PluginDefinition("game.view", register: [rig.System("game.follow")])]));
        await app.StartAsync();
        var w = app.World;
        var (camera, first, second) = (w.Spawn(At(0, 0, 0)), w.Spawn(At(0, 0, 0)), w.Spawn(At(50, 0, 0)));
        uint Cuts() => w.TryGet(camera, out CameraShown shown) ? shown.Cut : 0;
        void Steps(int n) { for (var i = 0; i < n; i++) app.Step(1d / 60); }

        rig.Follow(camera, first, new CameraOrbit(5));
        Steps(3);
        Assert.Equal(1u, Cuts());
        rig.Follow(camera, second, new CameraOrbit(5));
        Steps(3);
        Assert.Equal(1u, Cuts());
        rig.Teleport();
        Assert.Equal(1u, Cuts());
        Steps(3);
        Assert.Equal(2u, Cuts());
        Assert.Equal(50f, w.Get<GlobalTransform>(camera).Translation.X, .001f);
    }

    [Fact]
    public async Task EachMovesItsOwnCameraAndLetsGoOfTheOneBefore()
    {
        var (left, right) = (new FollowCamera(), new FollowCamera());
        await using var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, JoltPhysicsPlugin.Instance,
                new PluginDefinition("game.view", register: [left.System("game.left"), right.System("game.right")])]));
        await app.StartAsync();
        var w = app.World;
        var (one, two, three, first, second) = (w.Spawn(At(0, 0, 0)), w.Spawn(At(0, 0, 0)), w.Spawn(At(0, 0, 0)), w.Spawn(At(0, 0, 0)), w.Spawn(At(50, 0, 0)));
        Vector3 Of(Entity camera) => w.Get<Transform>(camera).Translation;
        left.Follow(one, first, new CameraOrbit(5, HalfLife: 0));
        right.Follow(two, second, new CameraOrbit(5, HalfLife: 0));
        app.Step(1d / 60);
        Assert.Equal((new Vector3(0, 0, 5), new Vector3(50, 0, 5)), (Of(one), Of(two)));

        left.Follow(three, first, new CameraOrbit(7, HalfLife: 0));
        app.Step(1d / 60);
        w.Set(one, new Transform(new Vector3(9, 9, 9)));
        w.Set(first, new Transform(new Vector3(1, 0, 0)));
        w.Set(second, new Transform(new Vector3(52, 0, 0)));
        app.Step(1d / 60);
        Assert.Equal((new Vector3(9, 9, 9), new Vector3(1, 0, 7), new Vector3(52, 0, 5)), (Of(one), Of(three), Of(two)));
        Assert.False(w.Has<FollowCameraState>(one));
    }

    [Fact]
    public async Task AWorldPutBackToAnEarlierStepHasEachCameraAsItWasThen()
    {
        var (left, right) = (new FollowCamera(), new FollowCamera());
        Entity one = default, two = default, first = default, second = default;
        var turns = SystemDefinition.Define("game.turns", on: CoreSchedules.Update, paramsMap: new() { ["world"] = SystemParam.World() }, run: ctx =>
        {
            var frame = ctx.World.GetResource(CoreResources.Time).Frame;
            // Asked once and never again: from then on only the World knows.
            if (frame == 2) left.Follow(one, first, new CameraOrbit(5, Yaw: 1));
            if (frame == 12) left.Follow(two, first, new CameraOrbit(3, Yaw: 2));
            if (frame == 14) left.Teleport();
            if (frame == 4) right.Follow(two, second, new CameraOrbit(5, Pitch: 1));
            if (frame == 12) right.Follow(one, second, new CameraOrbit(9, Pitch: .5f));
        });
        await using var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, JoltPhysicsPlugin.Instance,
                new PluginDefinition("game.view", register: [turns, left.System("game.left"), right.System("game.right")])]));
        await app.StartAsync();
        var w = app.World;
        (one, two, first, second) = (w.Spawn(At(0, 0, 0)), w.Spawn(At(0, 0, 0)), w.Spawn(At(0, 0, 0)), w.Spawn(At(50, 0, 0)));
        List<StepImage> images = [app.Capture()];
        List<object> shown = [];
        object Shown() => (w.Get<Transform>(one), w.Get<Transform>(two), left.Pose, right.Pose, left.HasTarget, right.HasTarget, WorldHasher.Compute(w).Hash);
        for (var i = 0; i < 20; i++)
        {
            app.Step(1d / 60);
            images.Add(app.Capture());
            shown.Add(Shown());
        }
        Assert.Equal(shown.Count, shown.Distinct().Count());

        foreach (var back in new[] { 0, 3, 11, 13, 18 })
        {
            app.GoBack(images[back]);
            if (back > 0) Assert.Equal(shown[back - 1], Shown());
            for (var i = back; i < 20; i++)
            {
                app.Step(1d / 60);
                Assert.Equal(shown[i], Shown());
            }
        }
    }

    [Theory]
    [InlineData(30)]
    [InlineData(60)]
    [InlineData(144)]
    public void OrbitAndSwitchUseElapsedTimeWithoutRestartingTransitions(int rate)
    {
        var rig = new FollowCamera();
        var first = new CameraOrbit(4, HalfLife: .5f);
        var initial = rig.Update(Vector3.Zero, first, 1d / rate);
        Assert.Equal(new Vector3(0, 0, 4), initial.Translation);
        for (int i = 0; i < rate; i++)
            rig.Update(new Vector3(12, 0, 0), first, 1d / rate);
        Assert.Equal(9f, rig.Pose.Translation.X, .001f);
        var turned = first with { Yaw = MathF.PI / 2, Pitch = .35f };
        rig.Teleport();
        var rotated = rig.Update(Vector3.Zero, turned, 1d / rate);
        Assert.True(rotated.Translation.X > 3 && rotated.Translation.Y > 1);
        var q = new Quaternion(rotated.Rotation.X, rotated.Rotation.Y, rotated.Rotation.Z, rotated.Rotation.W);
        Assert.True(Vector3.Distance(Vector3.Transform(-Vector3.UnitZ, q), -Vector3.Normalize(rotated.Translation)) < .0001f);
        Assert.Equal(rotated, rig.Update(new Vector3(50, 0, 0), first, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => rig.Update(Vector3.Zero, first with { Radius = float.NaN }, 1));
    }
}
