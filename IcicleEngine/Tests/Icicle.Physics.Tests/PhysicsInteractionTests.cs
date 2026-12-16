using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

public sealed class PhysicsInteractionTests
{
    private static async Task<App> StartAppAsync(bool interpolate = true)
    {
        var app = App.Create(new AppOptions(
            Plugins:
            [
                TransformPlugin.Instance,
                VolumePlugin.Instance,
                (JoltPhysicsPlugin.Instance, new JsonObject { ["interpolate"] = interpolate }),
            ],
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        return app;
    }

    private static float[] Vec3(float x, float y, float z) => [x, y, z];

    [Fact]
    public async Task CollisionLayers_RequireMutualBidirectionalMatch()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        // Ground on layer 1 (0b001), accepts only layer 2 (0b010).
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(
                ("shape", "box"),
                ("halfExtents", Vec3(30f, 0.5f, 30f)),
                ("layers", 1u),
                ("mask", 2u)));

        // A: layer 2, mask 1 -> mutual match, must land on floor!
        var mutual = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-4f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("layers", 2u), ("mask", 1u)));

        // B: layer 2, mask 4 -> ground wants B, but B rejects ground -> must pass through!
        var oneWayA = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("layers", 2u), ("mask", 4u)));

        // C: layer 4, mask 1 -> C wants ground, but ground rejects C -> must pass through!
        var oneWayB = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(4f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("layers", 4u), ("mask", 1u)));

        for (var i = 0; i < 120; i++) app.Step(1.0 / 60.0);

        Assert.InRange(((float[])w.Get(mutual, CoreComponents.Transform)!["translation"]!)[1], 0.35f, 0.65f);
        Assert.True(((float[])w.Get(oneWayA, CoreComponents.Transform)!["translation"]!)[1] < -5f);
        Assert.True(((float[])w.Get(oneWayB, CoreComponents.Transform)!["translation"]!)[1] < -5f);
    }

    [Fact]
    public async Task Sensor_EmitsEnteredAndExitedWithoutPushResponse()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        var sensor = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(
                ("shape", "box"),
                ("halfExtents", Vec3(2f, 0.5f, 2f)),
                ("flags", (uint)ColliderFlags.Sensor)));

        var probe = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("linearDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)));

        var enteredReader = new MessageReader(w.Messages, PhysicsMessages.SensorEntered);
        var exitedReader = new MessageReader(w.Messages, PhysicsMessages.SensorExited);
        var colStartReader = new MessageReader(w.Messages, PhysicsMessages.CollisionStarted);
        var colEndReader = new MessageReader(w.Messages, PhysicsMessages.CollisionEnded);

        var enters = new List<(Entity Sensor, Entity Other)>();
        var exits = new List<(Entity Sensor, Entity Other)>();
        var colStarts = 0;
        var colEnds = 0;

        for (var i = 0; i < 120; i++)
        {
            app.Step(1.0 / 60.0);
            enteredReader.BeginWindow();
            foreach (var m in enteredReader.Read())
                enters.Add(((Entity)m["sensor"]!, (Entity)m["other"]!));
            exitedReader.BeginWindow();
            foreach (var m in exitedReader.Read())
                exits.Add(((Entity)m["sensor"]!, (Entity)m["other"]!));
            colStartReader.BeginWindow();
            foreach (var m in colStartReader.Read())
            {
                Assert.True((((uint)m["flags"]!) & (uint)ColliderFlags.Sensor) != 0u);
                colStarts++;
            }
            colEndReader.BeginWindow();
            foreach (var _ in colEndReader.Read()) colEnds++;
        }

        Assert.Single(enters);
        Assert.Equal((sensor, probe), enters[0]);
        Assert.Single(exits);
        Assert.Equal((sensor, probe), exits[0]);
        Assert.Equal(1, colStarts);
        Assert.Equal(1, colEnds);

        // Probe must have fallen freely right through the sensor without any upward impulse!
        var finalY = ((float[])w.Get(probe, CoreComponents.Transform)!["translation"]!)[1];
        // Free-fall from y=2 over t=2s: 2 - 0.5 * 9.81 * 4 = -17.62 m
        Assert.InRange(finalY, -18.5f, -16.5f);
    }

    [Fact]
    public async Task CollisionEvents_CanonicalOrderAndNormalAToB_PersistAcrossSleep()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        var floor = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(
                ("shape", "box"),
                ("halfExtents", Vec3(10f, 0.5f, 10f)),
                ("flags", (uint)ColliderFlags.Events)));

        var box = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 1.0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "box")));

        var startReader = new MessageReader(w.Messages, PhysicsMessages.CollisionStarted);
        var endReader = new MessageReader(w.Messages, PhysicsMessages.CollisionEnded);
        var starts = new List<Dictionary<string, object?>>();
        var ends = 0;

        for (var i = 0; i < 240; i++)
        {
            app.Step(1.0 / 60.0);
            startReader.BeginWindow();
            starts.AddRange(startReader.Read());
            endReader.BeginWindow();
            foreach (var _ in endReader.Read()) ends++;
        }

        Assert.NotEmpty(starts);
        var first = starts[0];
        var a = (Entity)first["a"]!;
        var b = (Entity)first["b"]!;
        Assert.True(a.Raw < b.Raw);
        Assert.Equal(floor, a);
        Assert.Equal(box, b);
        var normal = (float[])first["normal"]!;
        // floor (a) -> box (b) points upward (+Y).
        Assert.True(normal[1] > 0.9f, $"Expected normal pointing floor->box (+Y), got [{normal[0]}, {normal[1]}, {normal[2]}].");
        // Falling asleep while resting must not emit a spurious CollisionEnded.
        Assert.Equal(0, ends);

        // Despawning the box emits CollisionEnded.
        w.Despawn(box);
        app.Step(1.0 / 60.0);
        endReader.BeginWindow();
        foreach (var _ in endReader.Read()) ends++;
        Assert.Equal(1, ends);
    }

    [Fact]
    public async Task Teleport_DirectTransformWrite_TakesEffectOnNextStep()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, 0f, 0f)));

        var body = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)));

        app.Step(1.0 / 60.0);
        var handleBefore = (uint)w.Get(body, PhysicsComponents.PhysicsHandle)!["handle"]!;

        // Direct Transform mutation (Teleport).
        PhysicsStep.Teleport(w, body, new Vector3(12f, 5f, -3f));
        app.Step(1.0 / 60.0);

        var handleAfter = (uint)w.Get(body, PhysicsComponents.PhysicsHandle)!["handle"]!;
        Assert.Equal(handleBefore, handleAfter);

        var tr = (float[])w.Get(body, CoreComponents.Transform)!["translation"]!;
        Assert.Equal(12f, tr[0], precision: 4);
        Assert.Equal(5f, tr[1], precision: 4);
        Assert.Equal(-3f, tr[2], precision: 4);

        var queries = w.GetObjectResource<IPhysicsQueries>(PhysicsResources.Queries)!;
        var info = queries.GetBody(body)!.Value;
        Assert.Equal(12f, info.Translation.X, precision: 4);
        Assert.Equal(5f, info.Translation.Y, precision: 4);
        Assert.Equal(-3f, info.Translation.Z, precision: 4);
    }

    [Fact]
    public async Task Teleport_KinematicBody_JumpsWithoutSweepingThroughBodiesInBetween()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, 0f, 0f)));

        var platform = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "kinematic")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f))));
        var crate = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(5f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("linearDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f))));
        app.Step(1.0 / 60.0);

        PhysicsStep.Teleport(w, platform, new Vector3(10f, 0f, 0f));
        app.Step(1.0 / 60.0);

        var queries = w.GetObjectResource<IPhysicsQueries>(PhysicsResources.Queries)!;
        Assert.Equal(10f, queries.GetBody(platform)!.Value.Translation.X, precision: 4);
        var platformV = (float[])w.Get(platform, PhysicsComponents.Velocity)!["linear"]!;
        Assert.InRange(platformV[0], -0.01f, 0.01f);
        var crateV = (float[])w.Get(crate, PhysicsComponents.Velocity)!["linear"]!;
        Assert.InRange(crateV[0], -0.01f, 0.01f);
        Assert.Equal(5f, ((float[])w.Get(crate, CoreComponents.Transform)!["translation"]!)[0], precision: 4);
    }

    [Fact]
    public async Task Teleport_KinematicBodyFromAFixedSystemAfterPhysics_JumpsOnTheNextStep()
    {
        Entity platform = default;
        var teleportNow = false;
        var game = new PluginDefinition(
            "test.teleporter",
            build: (b, _) => b.AddSystems(CoreSchedules.FixedUpdate, [SystemDefinition.Define(
                "test.teleporter.run",
                ctx =>
                {
                    if (!teleportNow) return;
                    teleportNow = false;
                    PhysicsStep.Teleport(ctx.World, platform, new Vector3(10f, 0f, 0f));
                },
                paramsMap: new() { ["world"] = SystemParam.World() },
                on: CoreSchedules.FixedUpdate,
                after: [PhysicsPlugin.PhysicsSetId])]));
        await using var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, JoltPhysicsPlugin.Instance, game],
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, 0f, 0f)));
        platform = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "kinematic")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f))));
        var crate = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(5f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("linearDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f))));
        app.Step(1.0 / 60.0);

        teleportNow = true;
        app.Step(1.0 / 60.0);
        app.Step(1.0 / 60.0);

        var queries = w.GetObjectResource<IPhysicsQueries>(PhysicsResources.Queries)!;
        Assert.Equal(10f, queries.GetBody(platform)!.Value.Translation.X, precision: 4);
        var platformV = (float[])w.Get(platform, PhysicsComponents.Velocity)!["linear"]!;
        Assert.InRange(platformV[0], -0.01f, 0.01f);
        Assert.Equal(5f, ((float[])w.Get(crate, CoreComponents.Transform)!["translation"]!)[0], precision: 4);
    }

    [Fact]
    public async Task Teleport_KinematicBodyWithoutInterpolation_MovesKinematicallyAgainAfterTheJump()
    {
        await using var app = await StartAppAsync(interpolate: false);
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, 0f, 0f)));
        var platform = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "kinematic")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f))));
        app.Step(1.0 / 60.0);

        PhysicsStep.Teleport(w, platform, new Vector3(10f, 0f, 0f));
        app.Step(1.0 / 60.0);
        w.Insert(platform, CoreComponents.Transform.Init(("translation", Vec3(11f, 0f, 0f))));
        app.Step(1.0 / 60.0);

        var platformV = (float[])w.Get(platform, PhysicsComponents.Velocity)!["linear"]!;
        Assert.Equal(60f, platformV[0], precision: 1);
    }

    [Fact]
    public async Task Teleport_InterpolatedGlobalTransform_StartsAtTheNewPose()
    {
        await using var app = await StartAppAsync(interpolate: true);
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, 0f, 0f)));

        var body = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("linearDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)),
            PhysicsComponents.Velocity.Init(("linear", Vec3(6f, 0f, 0f))));
        const double step = 1.0 / 60.0;
        app.Step(step);
        app.Step(step);

        PhysicsStep.Teleport(w, body, new Vector3(12f, 0f, 0f));
        app.Step(step);
        app.Step(step * 0.5);

        // At most one step of 6 m/s motion past the teleported pose, never between the old and new poses.
        var gt = (float[])w.Get(body, CoreComponents.GlobalTransform)!["matrix"]!;
        Assert.InRange(gt[3], 11.999f, 12.101f);
    }

    [Fact]
    public async Task Teleport_CharacterTransformWrittenDirectly_InterpolationStartsAtTheNewPosition()
    {
        await using var app = await StartAppAsync(interpolate: true);
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, 0f, 0f)));
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.CharacterController.Init(),
            PhysicsComponents.CharacterMove.Init(("velocity", Vec3(6f, 0f, 0f))));
        const double step = 1.0 / 60.0;
        app.Step(step);
        app.Step(step);

        w.Insert(hero, CoreComponents.Transform.Init(("translation", Vec3(12f, 0f, 0f))));
        app.Step(step);
        app.Step(step * 0.5);

        var gt = (float[])w.Get(hero, CoreComponents.GlobalTransform)!["matrix"]!;
        Assert.InRange(gt[3], 11.999f, 12.101f);
    }

    [Fact]
    public async Task Teleport_BodyAndCharacterInTheSameStep_BothStartInterpolationAtTheirNewPoses()
    {
        await using var app = await StartAppAsync(interpolate: true);
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, 0f, 0f)));
        var body = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("linearDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)),
            PhysicsComponents.Velocity.Init(("linear", Vec3(6f, 0f, 0f))));
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 5f))),
            PhysicsComponents.CharacterController.Init(),
            PhysicsComponents.CharacterMove.Init(("velocity", Vec3(6f, 0f, 0f))));
        const double step = 1.0 / 60.0;
        app.Step(step);
        app.Step(step);

        w.Insert(body, CoreComponents.Transform.Init(("translation", Vec3(12f, 0f, 0f))));
        PhysicsStep.Teleport(w, hero, new Vector3(12f, 0f, 5f));
        app.Step(step);
        app.Step(step * 0.5);

        Assert.InRange(((float[])w.Get(body, CoreComponents.GlobalTransform)!["matrix"]!)[3], 11.999f, 12.101f);
        Assert.InRange(((float[])w.Get(hero, CoreComponents.GlobalTransform)!["matrix"]!)[3], 11.999f, 12.101f);
    }

    [Fact]
    public async Task Teleport_CharacterOntoItsOwnPosition_ZeroesItsFallVelocity()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, -6f, 0f)));
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 10f, 0f))),
            PhysicsComponents.CharacterController.Init(),
            PhysicsComponents.CharacterMove.Init());
        for (var i = 0; i < 10; i++) app.Step(1.0 / 60.0);
        var tr = (float[])w.Get(hero, CoreComponents.Transform)!["translation"]!;

        PhysicsStep.Teleport(w, hero, new Vector3(tr[0], tr[1], tr[2]));
        app.Step(1.0 / 60.0);

        // One step of fall from rest at 6 m/s² is 0.1 m/s; without the reset it would be 1.1 m/s.
        var fall = ((float[])w.Get(hero, PhysicsComponents.CharacterState)!["velocity"]!)[1];
        Assert.InRange(fall, -0.101f, -0.099f);
    }

    [Fact]
    public async Task Teleport_Character2DDepthOnlyWrite_KeepsFalling()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 10f, 0f))),
            PhysicsComponents.CharacterController2D.Init());
        for (var i = 0; i < 10; i++) app.Step(1.0 / 60.0);
        var tr = (float[])w.Get(hero, CoreComponents.Transform)!["translation"]!;
        var fallBefore = ((float[])w.Get(hero, PhysicsComponents.CharacterState2D)!["velocity"]!)[1];

        // 2D physics ignores depth, so a z-only write must not reset the fall like a teleport would.
        w.Insert(hero, CoreComponents.Transform.Init(("translation", Vec3(tr[0], tr[1], -3f))));
        app.Step(1.0 / 60.0);

        var fallAfter = ((float[])w.Get(hero, PhysicsComponents.CharacterState2D)!["velocity"]!)[1];
        Assert.True(fallAfter < fallBefore, $"Expected the fall to keep accelerating, got {fallBefore} then {fallAfter}.");
        Assert.Equal(-3f, ((float[])w.Get(hero, CoreComponents.Transform)!["translation"]!)[2]);
    }

    [Fact]
    public async Task KinematicBody_PushesDynamicBodyOutOfTheWay()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, 0f, 0f)));

        var pusher = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-2f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "kinematic")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f))));

        var target = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("linearDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f))));

        for (var i = 1; i <= 40; i++)
        {
            var x = -2f + i * 0.1f; // 6 m/s along +X
            w.Insert(pusher, CoreComponents.Transform.Init(("translation", Vec3(x, 0f, 0f))));
            app.Step(1.0 / 60.0);
        }

        var targetX = ((float[])w.Get(target, CoreComponents.Transform)!["translation"]!)[0];
        var targetVx = ((float[])w.Get(target, PhysicsComponents.Velocity)!["linear"]!)[0];
        Assert.True(targetX > 2.5f, $"Expected kinematic pusher to shove dynamic box past x=2.5, got {targetX}.");
        Assert.True(targetVx > 1f, $"Expected positive push velocity, got {targetVx}.");
    }

    [Fact]
    public async Task PhysicsInterpolation_OnlyWritesGlobalTransform_PreservesTransformAndWorldHash()
    {
        await using var appInterp = await StartAppAsync(interpolate: true);
        await using var appRaw = await StartAppAsync(interpolate: false);

        static (Entity Root, Entity Child) SpawnMoving(World w)
        {
            w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, 0f, 0f)));
            var root = w.Spawn(
                CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
                PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("linearDamping", 0f)),
                PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)),
                PhysicsComponents.Velocity.Init(("linear", Vec3(6f, 0f, 0f))));
            var child = w.Spawn(
                CoreComponents.ChildOf.Init(("parent", root)),
                CoreComponents.Transform.Init(("translation", Vec3(0f, 2f, 0f))));
            return (root, child);
        }

        var (rInterp, cInterp) = SpawnMoving(appInterp.World);
        var (rRaw, _) = SpawnMoving(appRaw.World);

        // Run 2 full fixed steps (0 -> 0.1 -> 0.2), then 0.5 fixed step (accumulator = 0.5 * step).
        const double step = 1.0 / 60.0;
        appInterp.Step(step);
        appRaw.Step(step);
        appInterp.Step(step);
        appRaw.Step(step);

        var yHashBefore = WorldHasher.Compute(appInterp.World).Hash;
        Assert.Equal(yHashBefore, WorldHasher.Compute(appRaw.World).Hash);

        appInterp.Step(step * 0.5);
        appRaw.Step(step * 0.5);

        // WorldHash and Transform MUST be identical whether interpolation is on or off!
        Assert.Equal(WorldHasher.Compute(appRaw.World).Hash, WorldHasher.Compute(appInterp.World).Hash);
        var tfInterp = (float[])appInterp.World.Get(rInterp, CoreComponents.Transform)!["translation"]!;
        var tfRaw = (float[])appRaw.World.Get(rRaw, CoreComponents.Transform)!["translation"]!;
        Assert.Equal(tfRaw[0], tfInterp[0]);
        Assert.Equal(0.2f, tfInterp[0], precision: 4);

        // GlobalTransform on interpolated app sits halfway between step 1 (0.1) and step 2 (0.2) -> 0.15!
        var gtInterp = (float[])appInterp.World.Get(rInterp, CoreComponents.GlobalTransform)!["matrix"]!;
        var gtRaw = (float[])appRaw.World.Get(rRaw, CoreComponents.GlobalTransform)!["matrix"]!;
        Assert.InRange(gtInterp[3], 0.145f, 0.155f);
        Assert.InRange(gtRaw[3], 0.195f, 0.205f);

        // Child subtree follows interpolated root GlobalTransform.
        var childGt = (float[])appInterp.World.Get(cInterp, CoreComponents.GlobalTransform)!["matrix"]!;
        Assert.InRange(childGt[3], 0.145f, 0.155f);
        Assert.InRange(childGt[7], 1.99f, 2.01f);
    }

    [Fact]
    public async Task ExternalForceAndImpulse_ActAndImpulseClearsAfterOneStep()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, 0f, 0f)));

        var impBody = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("mass", 2f), ("linearDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "box")),
            PhysicsComponents.ExternalImpulse.Init(("linear", Vec3(6f, 0f, 0f))));

        var frcBody = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 4f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("mass", 2f), ("linearDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "box")),
            PhysicsComponents.ExternalForce.Init(("force", Vec3(4f, 0f, 0f))));

        app.Step(1.0 / 60.0);
        // Impulse of 6 N*s on 2 kg -> 3 m/s, and cleared to zero!
        var impVel = (float[])w.Get(impBody, PhysicsComponents.Velocity)!["linear"]!;
        Assert.InRange(impVel[0], 2.95f, 3.05f);
        var remImp = (float[])w.Get(impBody, PhysicsComponents.ExternalImpulse)!["linear"]!;
        Assert.Equal([0f, 0f, 0f], remImp);

        // After 59 more steps (1 second total), impulse body stays at 3 m/s, force body accelerates to 2 m/s.
        for (var i = 0; i < 59; i++) app.Step(1.0 / 60.0);
        Assert.InRange(((float[])w.Get(impBody, PhysicsComponents.Velocity)!["linear"]!)[0], 2.95f, 3.05f);
        Assert.InRange(((float[])w.Get(frcBody, PhysicsComponents.Velocity)!["linear"]!)[0], 1.95f, 2.05f);
    }
}
