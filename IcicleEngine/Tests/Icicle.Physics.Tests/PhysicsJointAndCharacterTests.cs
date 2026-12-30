using System.Numerics;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

public sealed class PhysicsJointAndCharacterTests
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
    private static float[] Vec2(float x, float y) => [x, y];
    private static Vector3 PosOf(World w, Entity e)
    {
        var t = (float[])w.Get(e, CoreComponents.Transform)!["translation"]!;
        return new Vector3(t[0], t[1], t[2]);
    }

    [Fact]
    public async Task FixedJoint_HoldsDynamicBodyRigidlyToStaticAnchor()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        var anchor = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.25f, 0.25f, 0.25f))));

        var child = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(2f, 5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("mass", 1f)),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.25f, 0.25f, 0.25f))));

        w.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Fixed, BodyA = anchor, BodyB = child, AnchorA = new Vector3(1f, 0f, 0f), AnchorB = new Vector3(-1f, 0f, 0f) });

        for (var i = 0; i < 90; i++) app.Step(1.0 / 60.0);

        var p = PosOf(w, child);
        Assert.InRange(p.X, 1.85f, 2.15f);
        Assert.InRange(p.Y, 4.85f, 5.15f);
        Assert.InRange(p.Z, -0.1f, 0.1f);
    }

    [Fact]
    public async Task AJointHoldsTheAnchorsOfScaledBodies()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        static ComponentInit At(float[] translation, float[] scale) =>
            CoreComponents.Transform.Init(("translation", translation), ("scale", scale));
        static ComponentInit Body(string kind) => PhysicsComponents.RigidBody.Init(("kind", kind), ("gravityScale", 0f));
        var ball = PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.1f));

        var post = w.Spawn(At(Vec3(0f, 5f, 0f), Vec3(1f, 2f, 1f)), Body("static"), ball);
        var held = w.Spawn(At(Vec3(4f, 5f, 0f), Vec3(3f, 1f, 1f)), Body("dynamic"), ball);
        w.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Fixed, BodyA = post, BodyB = held, AnchorA = new Vector3(1f, 0f, 0f), AnchorB = new Vector3(-1f, 0f, 0f) });
        // An anchor on the world is a place in the world.
        var hung = w.Spawn(At(Vec3(0f, 9f, 4f), Vec3(1f, 2f, 1f)), Body("dynamic"), ball);
        w.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Point, BodyB = hung, AnchorA = new Vector3(0f, 10f, 4f), AnchorB = new Vector3(0f, 0.5f, 0f), Flags = PhysicsJointFlags.FixedToWorld });
        for (var i = 0; i < 60; i++) app.Step(1.0 / 60.0);

        Assert.True(Vector3.Distance(new Vector3(4f, 5f, 0f), PosOf(w, held)) < 0.02f, $"held at {PosOf(w, held)}");
        Assert.True(Vector3.Distance(new Vector3(0f, 9f, 4f), PosOf(w, hung)) < 0.02f, $"hung at {PosOf(w, hung)}");

        // A sphere is as large as its largest axis, so this scale leaves the body as it was and still moves the anchor.
        w.Insert(post, CoreComponents.Transform.Init(("scale", Vec3(2f, 2f, 1f))));
        for (var i = 0; i < 240; i++) app.Step(1.0 / 60.0);
        Assert.True(Vector3.Distance(new Vector3(5f, 5f, 0f), PosOf(w, held)) < 0.05f, $"held at {PosOf(w, held)}");
    }

    [Fact]
    public async Task Joint_WithoutBodyValue_FailsTheStepInsteadOfWaitingForever()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        var body = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("mass", 1f)),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.25f)));

        var noB = w.Spawn(PhysicsComponents.PhysicsJoint.Init(("kind", "point"), ("bodyA", body)));
        var ex = Assert.ThrowsAny<Exception>(() => app.Step(1.0 / 60.0));
        Assert.Contains("bodyB", ex.ToString());
        w.Despawn(noB);

        w.Spawn(PhysicsComponents.PhysicsJoint.Init(("kind", "point"), ("bodyB", body)));
        ex = Assert.ThrowsAny<Exception>(() => app.Step(1.0 / 60.0));
        Assert.Contains("bodyA", ex.ToString());
    }

    [Fact]
    public async Task PointJoint_ActsAsPendulumKeepingPivotDistanceConstant()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        var bob = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(2f, 5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("mass", 1f), ("linearDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.25f)));

        var pivotWorld = new Vector3(0f, 5f, 0f);
        w.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Point, BodyB = bob, AnchorA = pivotWorld, AnchorB = new Vector3(-2f, 0f, 0f), Flags = PhysicsJointFlags.FixedToWorld });

        for (var i = 0; i < 45; i++) app.Step(1.0 / 60.0);

        var p = PosOf(w, bob);
        // Swung downward under gravity while staying ~2m from world pivot.
        Assert.True(p.Y < 4.5f, $"Expected pendulum bob to swing down, got y={p.Y}.");
        var dist = Vector3.Distance(p, pivotWorld);
        Assert.InRange(dist, 1.85f, 2.15f);
    }

    [Fact]
    public async Task DistanceJoint_EnforcesMaxDistanceLimit()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        var top = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 6f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.2f)));

        var hanging = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("mass", 1f)),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.2f)));

        w.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Distance, BodyA = top, BodyB = hanging, MinLimit = 0.5f, MaxLimit = 2.0f, SpringFrequency = 15f, SpringDamping = 0.8f });

        for (var i = 0; i < 120; i++) app.Step(1.0 / 60.0);

        var dist = Vector3.Distance(PosOf(w, top), PosOf(w, hanging));
        Assert.InRange(dist, 0.45f, 2.25f);
    }

    [Fact]
    public async Task HingeJoint_SpinsWithVelocityMotor_AndUpdatesTargetInPlaceWithoutRebuild()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(0f, 0f, 0f)));

        var door = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(1f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("mass", 1f), ("angularDamping", 0f)),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.1f))));

        var joint = w.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Hinge, BodyB = door, AnchorA = Vector3.Zero, AnchorB = new Vector3(-1f, 0f, 0f), AxisA = Vector3.UnitY, AxisB = Vector3.UnitY, MotorTarget = 3.0f, MotorMaxForce = 50f, Flags = PhysicsJointFlags.FixedToWorld });

        for (var i = 0; i < 25; i++) app.Step(1.0 / 60.0);

        var pw = w.GetObjectResource<PhysicsWorld>(PhysicsResources.World)!;
        var buildsAfterFirst = pw.JointBuildCount;
        Assert.Equal(1, buildsAfterFirst);
        var ang1 = ((float[])w.Get(door, PhysicsComponents.Velocity)!["angular"]!)[1];
        Assert.True(MathF.Abs(ang1) > 1.5f, $"Expected hinge motor spin around Y, got {ang1}.");

        // Update motorTarget in-place -> must reverse spin WITHOUT rebuilding joint!
        w.Insert(joint, PhysicsComponents.PhysicsJoint.Init(("motorTarget", -3.0f)));
        for (var i = 0; i < 30; i++) app.Step(1.0 / 60.0);

        Assert.Equal(buildsAfterFirst, pw.JointBuildCount);
        var ang2 = ((float[])w.Get(door, PhysicsComponents.Velocity)!["angular"]!)[1];
        Assert.True(ang1 * ang2 < 0f && MathF.Abs(ang2) > 1.5f, $"Expected motor reversal: before={ang1}, after={ang2}.");
        // Verify stats count active joint.
        Assert.Equal(1, pw.GetStats().Joints);
    }

    [Fact]
    public async Task SliderJoint_ConstrainsMotionToAxisAndRespectsLimits()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        w.InsertResource(PhysicsResources.Gravity, ("value", Vec3(10f, -9.81f, 5f)));

        var carriage = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("mass", 1f)),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.25f, 0.25f, 0.25f))));

        w.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Slider, BodyB = carriage, AnchorA = new Vector3(0f, 2f, 0f), AnchorB = Vector3.Zero, AxisA = Vector3.UnitX, AxisB = Vector3.UnitX, MinLimit = -1f, MaxLimit = 1.5f, Flags = PhysicsJointFlags.FixedToWorld });

        for (var i = 0; i < 120; i++) app.Step(1.0 / 60.0);

        var p = PosOf(w, carriage);
        // Moved along +X toward limit 1.5 while Y and Z stayed locked on line y=2, z=0.
        Assert.InRange(p.X, 1.2f, 1.7f);
        Assert.InRange(p.Y, 1.85f, 2.15f);
        Assert.InRange(p.Z, -0.15f, 0.15f);
    }

    [Fact]
    public async Task CharacterController_LandsOnFlatGround_ClimbsStep_DetectsSteepSlope_AndWorks2D()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        // Flat ground y <= 0.
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(20f, 0.5f, 20f))));

        // Low step at x in [2, 6], top at y = 0.25 (< stepUpHeight = 0.4).
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(4f, 0.125f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(2f, 0.125f, 4f))));

        // Steep ramp tilted ~65 degrees (> 45 deg maxSlopeAngle) at x = -10.
        var steepAngle = 65f * MathF.PI / 180f;
        var steepRot = Quaternion.CreateFromAxisAngle(Vector3.UnitZ, steepAngle);
        w.Spawn(
            CoreComponents.Transform.Init(
                ("translation", Vec3(-10f, 2f, 0f)),
                ("rotation", new[] { steepRot.X, steepRot.Y, steepRot.Z, steepRot.W })),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(4f, 0.25f, 4f))));

        // Capsule total half height = radius (0.35) + halfHeight (0.55) = 0.90 m.
        var hero = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 2.0f, 0f))),
            PhysicsComponents.CharacterController.Init(
                ("radius", 0.35f),
                ("halfHeight", 0.55f),
                ("stepUpHeight", 0.4f),
                ("stickToFloorDistance", 0.5f)));

        var climber = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-10.8f, 3.5f, 0f))),
            PhysicsComponents.CharacterController.Init(
                ("radius", 0.35f),
                ("halfHeight", 0.55f),
                ("maxSlopeAngle", 0.7853982f)));

        // 2D ground & 2D character.
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody2D.Init(("kind", "static")),
            PhysicsComponents.Collider2D.Init(("shape", "box"), ("halfExtents", Vec2(10f, 0.5f))));

        var hero2d = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 2.0f, -1f))),
            PhysicsComponents.CharacterController2D.Init(("radius", 0.35f), ("halfHeight", 0.55f)));

        var sawSteep = false;
        for (var i = 0; i < 90; i++)
        {
            app.Step(1.0 / 60.0);
            var cs = (string)w.Get(climber, PhysicsComponents.CharacterState)!["groundState"]!;
            if (cs == "onSteepGround") sawSteep = true;
        }

        // Hero landed cleanly on flat floor at y ~ 0.90.
        var heroState = w.Get(hero, PhysicsComponents.CharacterState)!;
        Assert.Equal("onGround", (string)heroState["groundState"]!);
        Assert.True(((float[])heroState["groundNormal"]!)[1] > 0.95f);
        Assert.InRange(PosOf(w, hero).Y, 0.85f, 0.98f);

        // 2D hero also landed and kept its visual Z depth.
        var hero2dState = w.Get(hero2d, PhysicsComponents.CharacterState2D)!;
        Assert.Equal("onGround", (string)hero2dState["groundState"]!);
        Assert.Equal(-1f, PosOf(w, hero2d).Z);
        Assert.InRange(PosOf(w, hero2d).Y, 0.85f, 0.98f);

        // Climber detected steep ground.
        Assert.True(sawSteep, "Expected character contacting 65-degree ramp to report onSteepGround.");

        // Walk hero forward (+X) to climb the 0.25m step (center should reach y ~ 1.15).
        w.Insert(hero, PhysicsComponents.CharacterMove.Init(("velocity", Vec3(4f, 0f, 0f))));
        for (var i = 0; i < 60; i++) app.Step(1.0 / 60.0);

        var heroPosAfterStep = PosOf(w, hero);
        Assert.True(heroPosAfterStep.X > 2.4f, $"Expected hero to climb past step edge x=2, got x={heroPosAfterStep.X}.");
        Assert.InRange(heroPosAfterStep.Y, 1.08f, 1.25f);
        Assert.Equal("onGround", (string)w.Get(hero, PhysicsComponents.CharacterState)!["groundState"]!);
    }
}
