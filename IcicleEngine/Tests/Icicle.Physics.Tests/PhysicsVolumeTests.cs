using System.Numerics;
using Icicle.Core;
using Icicle.Physics.Bepu;

namespace Icicle.Physics.Tests;

public sealed class PhysicsVolumeTests
{
    private static async Task<App> StartAppAsync()
    {
        var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, BepuPhysicsPlugin.Instance],
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        return app;
    }

    private static float[] Vec3(float x, float y, float z) => [x, y, z];

    [Fact]
    public async Task PhysicsVolume_ModifiesGravityAndDampingAtRuntime_WithoutRebuildingBodyHandle()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        // Low-gravity + high-drag water volume at x = 0..10.
        var volume = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(
                ("shape", "box"),
                ("halfExtents", Vec3(5f, 10f, 5f)),
                ("priority", 10)),
            PhysicsComponents.PhysicsVolume.Init(
                ("gravityScale", 0.2f),
                ("linearDrag", 4f),
                ("angularDrag", 5f)));

        var inside = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("linearDamping", 0f), ("angularDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)),
            PhysicsComponents.Velocity.Init(("angular", Vec3(0f, 10f, 0f))));

        var outside = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(20f, 5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("linearDamping", 0f), ("angularDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)),
            PhysicsComponents.Velocity.Init(("angular", Vec3(0f, 10f, 0f))));

        app.Step(1.0 / 60.0);
        var insideHandle = (uint)w.Get(inside, PhysicsComponents.PhysicsHandle)!["handle"]!;
        var outsideHandle = (uint)w.Get(outside, PhysicsComponents.PhysicsHandle)!["handle"]!;
        Assert.NotEqual(PhysicsConstants.NoBodyHandle, insideHandle);

        for (var i = 0; i < 45; i++) app.Step(1.0 / 60.0);

        var insideY = ((float[])w.Get(inside, CoreComponents.Transform)!["translation"]!)[1];
        var outsideY = ((float[])w.Get(outside, CoreComponents.Transform)!["translation"]!)[1];
        var insideAngY = ((float[])w.Get(inside, PhysicsComponents.Velocity)!["angular"]!)[1];
        var outsideAngY = ((float[])w.Get(outside, PhysicsComponents.Velocity)!["angular"]!)[1];

        Assert.True(insideY > outsideY + 1.5f, $"Expected volume body to fall much slower: inside={insideY}, outside={outsideY}.");
        Assert.True(insideAngY < outsideAngY * 0.25f, $"Expected angular drag to damp spin: inside={insideAngY}, outside={outsideAngY}.");

        // Mutate volume gravity override to upward + mutate RigidBody.gravityScale directly: handles MUST stay identical!
        w.Insert(volume, PhysicsComponents.PhysicsVolume.Init(
            ("gravity", Vec3(0f, 15f, 0f)),
            ("linearDrag", 0f),
            ("flags", (uint)PhysicsVolumeFlags.OverrideGravity)));
        w.Insert(outside, PhysicsComponents.RigidBody.Init(
            ("kind", "dynamic"),
            ("gravityScale", 0.1f),
            ("linearDamping", 2f),
            ("angularDamping", 2f)));

        var yBeforeUpdraft = insideY;
        for (var i = 0; i < 45; i++) app.Step(1.0 / 60.0);

        Assert.Equal(insideHandle, (uint)w.Get(inside, PhysicsComponents.PhysicsHandle)!["handle"]!);
        Assert.Equal(outsideHandle, (uint)w.Get(outside, PhysicsComponents.PhysicsHandle)!["handle"]!);
        var yAfterUpdraft = ((float[])w.Get(inside, CoreComponents.Transform)!["translation"]!)[1];
        Assert.True(yAfterUpdraft > yBeforeUpdraft + 1f, $"Expected override gravity to lift body: before={yBeforeUpdraft}, after={yAfterUpdraft}.");
    }

    [Fact]
    public async Task BlockingVolume_ForcesStaticKindAndSyncsColliderDimensions()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        var wall = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -1f, 0f))),
            VolumeComponents.Volume.Init(
                ("shape", "box"),
                ("halfExtents", Vec3(10f, 1f, 10f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.BlockingVolume.Init());

        var ball = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)));

        for (var i = 0; i < 90; i++) app.Step(1.0 / 60.0);

        Assert.Equal("static", (string)w.Get(wall, PhysicsComponents.RigidBody)!["kind"]!);
        var he = (float[])w.Get(wall, PhysicsComponents.Collider)!["halfExtents"]!;
        Assert.Equal([10f, 1f, 10f], he);

        var ballY = ((float[])w.Get(ball, CoreComponents.Transform)!["translation"]!)[1];
        Assert.InRange(ballY, 0.35f, 0.65f);
    }
}
