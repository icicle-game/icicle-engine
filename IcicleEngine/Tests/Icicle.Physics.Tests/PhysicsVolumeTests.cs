using System.Numerics;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

public sealed class PhysicsVolumeTests
{
    private static async Task<App> StartAppAsync()
    {
        var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, JoltPhysicsPlugin.Instance],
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
    [Fact]
    public async Task AVolumeCarriedByABodyPushesTheSameAtEveryFrameRate()
    {
        async Task<float[]> PushedTo(int framesPerStep)
        {
            await using var app = await StartAppAsync();
            var w = app.World;
            w.InsertResource(CoreResources.FixedTime, ("step", 1f / 64f), ("maxSteps", 4u));
            var carrier = w.Spawn(
                CoreComponents.Transform.Init(),
                PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("gravityScale", 0f)),
                PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.1f)),
                PhysicsComponents.Velocity.Init(("linear", new[] { 6f, 0f, 0f })));
            w.Spawn(
                CoreComponents.Transform.Init(),
                CoreComponents.ChildOf.Init(("parent", carrier)),
                VolumeComponents.Volume.Init(("shape", "sphere"), ("radius", 1f), ("blendRadius", 2f)),
                PhysicsComponents.PhysicsVolume.Init(("acceleration", new[] { 0f, 20f, 0f })));
            var pushed = w.Spawn(
                CoreComponents.Transform.Init(("translation", new[] { 3f, 0f, 2f })),
                PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("gravityScale", 0f)),
                PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.1f)));
            for (var i = 0; i < 60 * framesPerStep; i++) app.Step(1.0 / 64.0 / framesPerStep);
            return (float[])w.Get(pushed, CoreComponents.Transform)!["translation"]!;
        }

        var once = await PushedTo(framesPerStep: 1);
        Assert.True(once[1] > 0.1f, $"The volume passed without pushing: {once[1]}.");
        Assert.Equal(once, await PushedTo(framesPerStep: 4));
    }

    [Fact]
    public async Task PhysicsVolume_OverManyBodiesAndCharacters_StepsWithoutPerBodyAllocations()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(100f, 100f, 100f))),
            PhysicsComponents.PhysicsVolume.Init(
                ("gravityScale", 0.5f),
                ("linearDrag", 1f),
                ("buoyancy", 0.5f),
                ("acceleration", Vec3(1f, 0f, 0f)),
                ("flags", (uint)(PhysicsVolumeFlags.Fluid | PhysicsVolumeFlags.AffectCharacters))));
        for (var i = 0; i < 1000; i++)
        {
            w.Spawn(
                CoreComponents.Transform.Init(("translation", Vec3((i % 32) * 2f - 32f, 10f + (i / 32) * 2f, 0f))),
                PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
                PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.4f)));
        }
        for (var i = 0; i < 20; i++)
        {
            w.Spawn(
                CoreComponents.Transform.Init(("translation", Vec3(i * 2f - 20f, 5f, 10f))),
                PhysicsComponents.CharacterController.Init(),
                PhysicsComponents.CharacterMove.Init(("velocity", Vec3(1f, 0f, 0f))));
        }

        for (var i = 0; i < 10; i++) app.Step(1.0 / 60.0);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 10; i++) app.Step(1.0 / 60.0);
        var allocated = GC.GetAllocatedBytesForCurrentThread() - before;

        // About 5 KB per step is fixed scheduler overhead; one 8-byte allocation per body would add 80 KB.
        Assert.True(allocated < 64 * 1024, $"Expected no per-body allocations, got {allocated} bytes over 10 steps.");
    }

    /// <summary>The native library has the same powers as the engine, bit for bit.</summary>
    [Theory]
    [InlineData(0.3f)]
    [InlineData(2.5f)]
    [InlineData(47f)]
    [InlineData(900f)]
    public async Task PhysicsVolume_DragsCharactersByTheSamePowerOnEveryMachine(float drag)
    {
        await using var app = await StartAppAsync();
        app.World.Spawn(
            CoreComponents.Transform.Init(),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(50f, 50f, 50f))),
            PhysicsComponents.PhysicsVolume.Init(
                ("linearDrag", drag),
                ("acceleration", Vec3(6f, 0f, 0f)),
                ("flags", (uint)PhysicsVolumeFlags.AffectCharacters)));
        var hero = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 5f, 0f))),
            PhysicsComponents.CharacterController.Init(),
            PhysicsComponents.CharacterMove.Init());
        app.Step(1.0 / 60.0);
        var dt = app.World.Resource<FixedTimeData>().Step;
        Assert.Equal(6f * dt * SimMath.Exp(-drag * dt), app.World.Get<CharacterState>(hero).Velocity.X);
    }

    [Fact]
    public async Task PhysicsVolume_BuoysAndPushesCharacters_WithoutRewritingCharacterMove_AndStopsOnExit()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        var volume = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(50f, 50f, 50f))),
            PhysicsComponents.PhysicsVolume.Init(
                ("buoyancy", 2f),
                ("acceleration", Vec3(6f, 0f, 0f)),
                ("flags", (uint)(PhysicsVolumeFlags.Fluid | PhysicsVolumeFlags.AffectCharacters))));
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 5f, 0f))),
            PhysicsComponents.CharacterController.Init(),
            PhysicsComponents.CharacterMove.Init(("velocity", Vec3(1f, 0f, 0f))));
        var hero2d = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 5f, 0f))),
            PhysicsComponents.CharacterController2D.Init(),
            PhysicsComponents.CharacterMove2D.Init(("velocity", new[] { 1f, 0f })));

        for (var i = 0; i < 30; i++) app.Step(1.0 / 60.0);

        var vel = (float[])w.Get(hero, PhysicsComponents.CharacterState)!["velocity"]!;
        var vel2d = (float[])w.Get(hero2d, PhysicsComponents.CharacterState2D)!["velocity"]!;
        Assert.True(vel[1] > 0f, $"Expected buoyancy to lift the character, got vy={vel[1]}.");
        Assert.True(vel2d[1] > 0f, $"Expected buoyancy to lift the 2D character, got vy={vel2d[1]}.");
        Assert.True(vel[0] > 2f, $"Expected the volume force to push the character, got vx={vel[0]}.");
        Assert.True(vel2d[0] > 2f, $"Expected the volume force to push the 2D character, got vx={vel2d[0]}.");
        Assert.Equal(new[] { 1f, 0f, 0f }, (float[])w.Get(hero, PhysicsComponents.CharacterMove)!["velocity"]!);
        Assert.Equal(new[] { 1f, 0f }, (float[])w.Get(hero2d, PhysicsComponents.CharacterMove2D)!["velocity"]!);

        w.Insert(volume, VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(50f, 50f, 50f)), ("flags", 0u)));
        app.Step(1.0 / 60.0);

        Assert.Equal(1f, ((float[])w.Get(hero, PhysicsComponents.CharacterState)!["velocity"]!)[0], 3);
        Assert.Equal(1f, ((float[])w.Get(hero2d, PhysicsComponents.CharacterState2D)!["velocity"]!)[0], 3);
    }

    private static Entity SpawnStaticBox(World w, float[] at, float[] halfExtents) => w.Spawn(
        CoreComponents.Transform.Init(("translation", at)),
        PhysicsComponents.RigidBody.Init(("kind", "static")),
        PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", halfExtents)));

    private static float[] StepHoldingStill(World w, App app, Entity hero, int steps)
    {
        for (var i = 0; i < steps; i++)
        {
            w.Insert(hero, PhysicsComponents.CharacterMove.Init(("velocity", Vec3(0f, 0f, 0f))));
            app.Step(1.0 / 60.0);
        }
        return (float[])w.Get(hero, PhysicsComponents.CharacterState)!["velocity"]!;
    }

    [Theory]
    [InlineData(0.7853982f)]
    [InlineData(0f)]
    [InlineData(1.6f)]
    public async Task WindVolume_PressingACharacterIntoAWall_DoesNotBankVelocity(float maxSlopeAngle)
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        SpawnStaticBox(w, Vec3(0f, -0.5f, 0f), Vec3(20f, 0.5f, 20f));
        var wall = SpawnStaticBox(w, Vec3(1.5f, 1.5f, 0f), Vec3(0.5f, 1.5f, 5f));
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(50f, 50f, 50f))),
            PhysicsComponents.PhysicsVolume.Init(("acceleration", Vec3(6f, 0f, 0f))));
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))),
            PhysicsComponents.CharacterController.Init(("maxSlopeAngle", maxSlopeAngle)),
            PhysicsComponents.CharacterMove.Init());

        StepHoldingStill(w, app, hero, 180);
        w.Despawn(wall);
        var vel = StepHoldingStill(w, app, hero, 2);

        Assert.True(vel[0] < 2f, $"Expected the wall to have absorbed the wind, got vx={vel[0]}.");
    }

    [Fact]
    public async Task WindVolume_KeepsPushingACharacterWalkingUpwind()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        SpawnStaticBox(w, Vec3(0f, -0.5f, 0f), Vec3(20f, 0.5f, 20f));
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(50f, 50f, 50f))),
            PhysicsComponents.PhysicsVolume.Init(("acceleration", Vec3(6f, 0f, 0f))));
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))),
            PhysicsComponents.CharacterController.Init(),
            PhysicsComponents.CharacterMove.Init(("velocity", Vec3(-5f, 0f, 0f))));

        for (var i = 0; i < 60; i++) app.Step(1.0 / 60.0);

        var vel = (float[])w.Get(hero, PhysicsComponents.CharacterState)!["velocity"]!;
        Assert.Equal(1f, vel[0], 0.2f);
    }

    [Fact]
    public async Task WindVolume_BlowingDiagonallyIntoAWall_SlidesTheCharacterAlongIt()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        SpawnStaticBox(w, Vec3(0f, -0.5f, 0f), Vec3(20f, 0.5f, 20f));
        SpawnStaticBox(w, Vec3(1.5f, 1.5f, 0f), Vec3(0.5f, 1.5f, 15f));
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(50f, 50f, 50f))),
            PhysicsComponents.PhysicsVolume.Init(("acceleration", Vec3(4f, 0f, 4f))));
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))),
            PhysicsComponents.CharacterController.Init(),
            PhysicsComponents.CharacterMove.Init());

        var vel = StepHoldingStill(w, app, hero, 60);

        Assert.True(vel[2] > 2f, $"Expected the wind along the wall to keep accelerating the character, got vz={vel[2]}.");
    }

    [Fact]
    public async Task WindVolume_KeepsPushingACharacterThatPushesAFreeBox()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        SpawnStaticBox(w, Vec3(0f, -0.5f, 0f), Vec3(20f, 0.5f, 20f));
        var box = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(1.5f, 0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f))));
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(50f, 50f, 50f))),
            PhysicsComponents.PhysicsVolume.Init(("acceleration", Vec3(6f, 0f, 0f)), ("flags", (uint)PhysicsVolumeFlags.AffectCharacters)));
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))),
            PhysicsComponents.CharacterController.Init(),
            PhysicsComponents.CharacterMove.Init());

        var vel = StepHoldingStill(w, app, hero, 120);

        var x = ((float[])w.Get(box, CoreComponents.Transform)!["translation"]!)[0];
        Assert.True(x > 3f, $"Expected the character to push the box downwind, got box x={x}.");
        Assert.True(vel[0] > 10f, $"Expected a box that gives way not to absorb the wind, got vx={vel[0]}.");
    }

    [Fact]
    public async Task WindVolume_BlowingUpAWalkableRamp_PushesTheCharacterUpIt()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        var tilt = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, 20f * MathF.PI / 180f);
        w.Spawn(
            CoreComponents.Transform.Init(
                ("translation", Vec3(0f, 0f, 0f)),
                ("rotation", new[] { tilt.X, tilt.Y, tilt.Z, tilt.W })),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(15f, 0.5f, 5f))));
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(50f, 50f, 50f))),
            PhysicsComponents.PhysicsVolume.Init(("acceleration", Vec3(8f, 0f, 0f))));
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-8f, -1f, 0f))),
            PhysicsComponents.CharacterController.Init(),
            PhysicsComponents.CharacterMove.Init());

        var vel = StepHoldingStill(w, app, hero, 150);

        Assert.True(vel[0] > 4f, $"Expected the wind to push the character up the ramp, got vx={vel[0]}.");
    }

    [Fact]
    public async Task BuoyantVolume_PressingACharacterIntoACeiling_DoesNotBankVelocity()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        SpawnStaticBox(w, Vec3(0f, -0.5f, 0f), Vec3(20f, 0.5f, 20f));
        var ceiling = SpawnStaticBox(w, Vec3(0f, 3f, 0f), Vec3(5f, 0.5f, 5f));
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(50f, 50f, 50f))),
            PhysicsComponents.PhysicsVolume.Init(
                ("buoyancy", 2f),
                ("flags", (uint)(PhysicsVolumeFlags.Fluid | PhysicsVolumeFlags.AffectCharacters))));
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))),
            PhysicsComponents.CharacterController.Init(),
            PhysicsComponents.CharacterMove.Init());

        StepHoldingStill(w, app, hero, 180);
        w.Despawn(ceiling);
        var vel = StepHoldingStill(w, app, hero, 2);

        Assert.True(vel[1] < 2f, $"Expected the ceiling to have absorbed the lift, got vy={vel[1]}.");
    }
}
