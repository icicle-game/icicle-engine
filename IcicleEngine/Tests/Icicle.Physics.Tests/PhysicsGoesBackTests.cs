using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Nature;
using Icicle.Physics.Jolt;
using Icicle.Physics.Nav;
using Icicle.Render;
using Icicle.Vrm;

namespace Icicle.Physics.Tests;

/// <summary>Every Message of physics and of Volumes so far, folded into one number.</summary>
[IcicleResource("game.Heard")]
public partial struct Heard
{
    public uint Count;
    public uint All;

    public void Add<T>(in T message) where T : unmanaged
    {
        Count++;
        foreach (var word in MemoryMarshal.Cast<byte, uint>(MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in message)))) All = All * 16777619u ^ word;
    }
}

/// <summary>
/// Each game here is played twice: once straight on, and once going some Steps back after every Step and playing them again. What it
/// does in a Step is up to the number of the Step alone, so it makes and removes the same things each time.
/// </summary>
public sealed class PhysicsGoesBackTests
{
    // At 144 Steps a second most have no FixedUpdate, at 30 a Step has two: what waits between them has to go back too.
    private static readonly double[] Deltas = [1.0 / 60, 1.0 / 144, 1.0 / 144, 1.0 / 30, 1.0 / 144, 1.0 / 90];

    private static readonly string[] Scenes = ["icicle.scene:yard.scene", "icicle.scene:court.scene"];

    private static readonly MemoryAssetSource Yard = MemoryAssetSource.FromText("game.scenes", Scenes.Select(static (scene, i) => (scene, i)).ToDictionary(static scene => scene.scene[13..], static scene => $$"""
        format = "icicle.scene@1"
        [components]
        "icicle.Transform" = 1
        "icicle.RigidBody" = 1
        "icicle.Collider" = 1
        "icicle.PhysicsJoint" = 1
        "icicle.CharacterController" = 1
        [[entities]]
        id = "post"
        [entities.components."icicle.Transform"]
        translation = [{{scene.i * 2}}, 3, 0]
        [entities.components."icicle.RigidBody"]
        [entities.components."icicle.Collider"]
        halfExtents = [0.2, 0.2, 0.2]
        [[entities]]
        id = "lamp"
        [entities.components."icicle.Transform"]
        translation = [{{scene.i * 2 + 1}}, 3, 0]
        [entities.components."icicle.RigidBody"]
        kind = "dynamic"
        [entities.components."icicle.Collider"]
        halfExtents = [0.2, 0.2, 0.2]
        [[entities]]
        id = "rope"
        [entities.components."icicle.PhysicsJoint"]
        kind = "point"
        bodyA = "post"
        bodyB = "lamp"
        anchorB = [-1, 0, 0]
        [[entities]]
        id = "guard"
        [entities.components."icicle.Transform"]
        translation = [{{scene.i}}, 2, 1]
        [entities.components."icicle.CharacterController"]
        """));

    private static async Task<App> StartAsync(Action<World, uint> game, PluginRef[] more)
    {
        var plays = SystemDefinition.Define("game.plays", on: CoreSchedules.Update, paramsMap: new() { ["world"] = SystemParam.World() },
            run: ctx => { if (ctx.World.GetResource(CoreResources.Time).Frame is > 0 and var frame) game(ctx.World, frame); });
        var hears = SystemDefinition.Define("game.hears", on: CoreSchedules.Update, run: static (ResMut<Heard> heard, MessageReader<CollisionStarted> started, MessageReader<CollisionEnded> ended,
            MessageReader<SensorEntered> entered, MessageReader<SensorExited> left, MessageReader<VolumeEntered> inside, MessageReader<VolumeExited> outside, MessageReader<VolumeHazard> hurt) =>
        {
            var all = heard.Value;
            foreach (var one in started) all.Add(one);
            foreach (var one in ended) all.Add(one);
            foreach (var one in entered) all.Add(one);
            foreach (var one in left) all.Add(one);
            foreach (var one in inside) all.Add(one);
            foreach (var one in outside) all.Add(one);
            foreach (var one in hurt) all.Add(one);
            heard.Value = all;
        });
        var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, JoltPhysicsPlugin.Instance, .. more, new PluginDefinition("game", register: [Heard.Definition, plays, hears, Yard])],
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        // So that no Asset comes while it goes back. The game begins with the Step after that.
        foreach (var scene in Scenes) app.Assets.Load(scene);
        await app.Assets.SettledAsync();
        app.Step(0);
        return app;
    }

    /// <summary>All that can be seen of the Physics World, down to the last bit, and the World Hash.</summary>
    private static string Shown(App app)
    {
        var physics = app.World.GetObjectResource<PhysicsWorld>(PhysicsResources.World)!;
        return string.Join('\n', physics.GetBodies().Select(body => $"{body} {physics.EntityOf(body.Handle)}")
            .Append((physics.GetStats() with { HeapBytes = 0 }).ToString()).Append(WorldHasher.Compute(app.World).Hash));
    }

    private static Task GoesBackAsync(int back, int steps, Action<World, uint> game) => GoesBackAsync(back, steps, () => game);

    private static async Task GoesBackAsync(int back, int steps, Func<Action<World, uint>> makeGame, params PluginRef[] more)
    {
        await using var plain = await StartAsync(makeGame(), more);
        await using var app = await StartAsync(makeGame(), more);
        var test = new SyncTest(app, back);
        StepImage? middle = null;
        List<string> shown = [];
        for (var step = 0; step < steps; step++)
        {
            var delta = Deltas[step % Deltas.Length];
            if (step == steps / 2) middle = app.Capture();
            plain.Step(delta);
            shown.Add(Shown(plain));
            test.BeforeStep();
            app.Step(delta);
            var different = test.AfterStep();
            Assert.True(different is null, $"Step {step + 1}: {string.Join('\n', (different ?? []).Take(4))}");
            Assert.True(shown[step] == Shown(app), $"Step {step + 1} is not that of a game that never went back.");
        }
        Assert.Equal((steps, 0), (test.Compared, test.Restarts));

        for (var again = 1; again <= 2; again++)
        {
            app.GoBack(middle!);
            for (var step = steps / 2; step < steps; step++)
            {
                app.Step(Deltas[step % Deltas.Length]);
                Assert.True(shown[step] == Shown(app), $"Step {step + 1} is different after going back from the end, time {again}.");
            }
        }
    }

    private static Entity Box(World world, Vector3 at, float half = 0.5f, RigidBodyKind kind = RigidBodyKind.Dynamic) =>
        world.Spawn(new Transform(at), new RigidBody { Kind = kind }, new Collider { Shape = ColliderShapeKind.Box, HalfExtents = new(half) });

    private static void Floor(World world) =>
        world.Spawn(new Transform(new Vector3(0f, -0.5f, 0f)), new RigidBody(), new Collider { HalfExtents = new(50f, 0.5f, 50f), Friction = 0.6f });

    private static Vector3 Side(uint turn) => new(MathF.Sin(turn), 0f, MathF.Cos(turn));

    private static readonly Vector3[][] Hulls = [.. new[] { 0.3f, 0.4f, 0.5f, 0.6f }.Select(static size =>
        new Vector3[] { new(size, 0f, 0f), new(-size, 0f, 0f), new(0f, size, 0f), new(0f, -size, 0f), new(0f, 0f, size), new(0f, 0f, -size) })];

    // The ways a game changes what physics holds. Each of them goes back a different way.
    private static readonly Dictionary<string, Action<World, uint>> Games = new()
    {
        ["boxes that fall on each other"] = static (world, frame) =>
        {
            if (frame != 1) return;
            Floor(world);
            for (var i = 0; i < 8; i++) Box(world, new Vector3(i % 2 * 0.3f, 0.6f + i * 1.05f, i % 3 * 0.2f));
        },
        ["bodies made and removed"] = static (world, frame) =>
        {
            if (frame == 1) Floor(world);
            if (frame % 3 == 1) Box(world, new Vector3(frame % 5 * 0.4f, 3f, frame % 4 * 0.3f), 0.3f);
            var boxes = Moving(world);
            if (frame % 20 == 19) foreach (var box in boxes) world.Despawn(box);
            else if (frame % 7 == 5) world.Despawn(boxes[(int)(frame * 5 % (uint)boxes.Count)]);
        },
        ["bodies pushed and put elsewhere"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                for (var i = 0; i < 6; i++) Box(world, new Vector3(i * 1.2f, 0.5f, 0f));
                return;
            }
            var boxes = Moving(world);
            var one = boxes[(int)(frame % 6)];
            if (frame % 4 == 1) world.Set(one, new Velocity { Linear = Side(frame) * 3f, Angular = new(0f, frame % 3, 0f) });
            if (frame % 5 == 2) world.Set(one, new ExternalImpulse { Linear = new Vector3(0f, 900f, 0f) });
            if (frame % 9 == 3) world.Set(one, new ExternalForce { Force = Side(frame) * 9000f });
            if (frame % 11 == 4) PhysicsStep.Teleport(world, one, new Vector3(0f, 2f, 1f));
            if (frame % 13 == 5) world.Set(one, world.Get<Transform>(one) with { Translation = new Vector3(1f, 3f, 0f) });
            if (frame % 17 == 6) world.Set(one, world.Get<RigidBody>(one) with { GravityScale = frame % 2 == 0 ? 0.2f : 1f, LinearDamping = 0.5f });
        },
        ["bodies at rest that wake up"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                for (var i = 0; i < 5; i++) Box(world, new Vector3(i * 1.5f, 0.5f, 0f));
                world.Spawn(new Transform(new Vector3(3f, 0.5f, 0f)), new RigidBody(), new Collider { HalfExtents = new(5f), Flags = ColliderFlags.Sensor });
            }
            // They are asleep long before.
            if (frame is 70 or 77) world.Set(Moving(world)[(int)(frame % 5)], new Velocity { Linear = Side(frame) * 4f });
            if (frame == 84) world.Despawn(Moving(world)[0]);
        },
        ["colliders that change"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                for (var i = 0; i < 4; i++) Box(world, new Vector3(i * 1.5f, 1f, 0f), 0.4f);
                var hull = world.Spawn(new Transform(new Vector3(9f, 2f, 0f)), new RigidBody { Kind = RigidBodyKind.Dynamic }, new Collider { Shape = ColliderShapeKind.ConvexHull });
                world.Insert(hull, PhysicsComponents.ConvexHull.Init(Hulls[0]));
                return;
            }
            var bodies = Moving(world);
            var one = bodies[(int)(frame % 4)];
            if (frame % 6 == 2) world.Set(one, world.Get<Collider>(one) with { HalfExtents = new Vector3(0.2f + frame % 5 * 0.1f) });
            if (frame % 10 == 3) world.Set(one, world.Get<Transform>(one) with { Scale = new Vector3(1f + frame % 3 * 0.25f) });
            if (frame % 8 == 5) world.Set(one, world.Get<Collider>(one) with { Shape = (ColliderShapeKind)(frame / 8 % 4), Radius = 0.3f, HalfHeight = 0.3f });
            if (frame % 14 == 7) world.Insert(bodies[4], PhysicsComponents.ConvexHull.Init(Hulls[frame % 4]));
            if (frame % 15 == 9) world.Remove<Collider>(one);
            if (frame % 15 == 12) foreach (var body in bodies) if (!world.Has<Collider>(body)) world.Set(body, new Collider());
        },
        ["a hull that is flat for a while"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                var hull = world.Spawn(new Transform(new Vector3(0f, 2f, 0f)), new RigidBody { Kind = RigidBodyKind.Dynamic }, new Collider { Shape = ColliderShapeKind.ConvexHull });
                world.Insert(hull, PhysicsComponents.ConvexHull.Init(Hulls[1]));
                return;
            }
            if (frame % 30 is 10 or 25) world.Set(Moving(world)[0], world.Get<Transform>(Moving(world)[0]) with { Scale = new Vector3(frame % 30 == 10 ? 0f : 1f) });
        },
        ["joints of every kind"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                for (var i = 0; i < 5; i++)
                {
                    var post = Box(world, new Vector3(i * 3f, 4f, 0f), 0.2f, RigidBodyKind.Static);
                    var hangs = Box(world, new Vector3(i * 3f + 1f, 4f, 0f), 0.3f);
                    world.Spawn(new PhysicsJoint
                    {
                        Kind = (PhysicsJointKind)i, BodyA = post, BodyB = hangs, AnchorB = new(-1f, 0f, 0f), AxisA = Vector3.UnitZ, AxisB = Vector3.UnitZ,
                        MotorMaxForce = 500f, MotorTarget = 1f,
                    });
                    var below = Box(world, new Vector3(i * 3f + 1f, 3.2f, 0f), 0.3f);
                    world.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Point, BodyA = hangs, BodyB = below, AnchorA = new(0f, -0.4f, 0f), AnchorB = new(0f, 0.4f, 0f) });
                }
                return;
            }
            var joints = Joints(world);
            var hinge = joints.Find(joint => world.Get<PhysicsJoint>(joint).Kind == PhysicsJointKind.Hinge);
            var slider = joints.Find(joint => world.Get<PhysicsJoint>(joint).Kind == PhysicsJointKind.Slider);
            if (frame % 6 == 2) world.Set(hinge, world.Get<PhysicsJoint>(hinge) with { MotorTarget = frame % 4 - 1.5f, Flags = frame % 12 == 2 ? PhysicsJointFlags.MotorPosition : 0 });
            // Too weak for the speed it is to reach, so that the force counts.
            if (frame % 6 == 4) world.Set(slider, world.Get<PhysicsJoint>(slider) with { MotorTarget = frame % 12 == 4 ? 30f : -30f, MotorMaxForce = 1f + frame % 5 });
            if (frame % 25 == 11) world.Despawn(joints[^1]);
            if (frame % 25 == 13)
            {
                var bodies = Moving(world);
                world.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Distance, BodyA = bodies[0], BodyB = bodies[^1], MaxLimit = 4f, MinLimit = 0f, SpringFrequency = 2f });
            }
            if (frame == 60) world.Despawn(Moving(world)[2]);
        },
        ["joints that wait for a body"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                var post = Box(world, new Vector3(0f, 4f, 0f), 0.2f, RigidBodyKind.Static);
                var hangs = Box(world, new Vector3(1f, 4f, 0f), 0.3f);
                world.Remove<Collider>(hangs);
                world.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Point, BodyA = post, BodyB = hangs, AnchorB = new(-1f, 0f, 0f) });
                return;
            }
            var body = Moving(world)[0];
            if (frame % 24 == 9) world.Set(body, new Collider { HalfExtents = new(0.3f) });
            if (frame % 24 == 23) world.Remove<Collider>(body);
        },
        ["characters that walk, jump and push"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                for (var i = 0; i < 3; i++) Walker(world, new Vector3(i * 2f, 0.9f, 0f));
                for (var i = 0; i < 4; i++) Box(world, new Vector3(i * 1.5f, 0.4f, 2f), 0.4f);
                world.Spawn(new Transform(new Vector3(0f, 0f, -4f), Quaternion.CreateFromAxisAngle(Vector3.UnitX, 0.5f)), new RigidBody(), new Collider { HalfExtents = new(9f, 0.3f, 2f) });
                return;
            }
            var walkers = Walkers(world);
            foreach (var walker in walkers)
                world.Set(walker, new CharacterMove { Velocity = Side(frame / 15 + walker.Index) * 3f + new Vector3(0f, 5f, 0f), Flags = frame % 30 == walker.Index ? CharacterMoveFlags.Jump : 0 });
            var one = walkers[(int)(frame % (uint)walkers.Count)];
            if (frame % 19 == 4) world.Set(one, world.Get<Transform>(one) with { Translation = new Vector3(0f, 2f, 0f) });
            if (frame % 19 == 8) PhysicsStep.Teleport(world, one, new Vector3(3f, 1f, 3f));
            if (frame % 19 == 12) world.Set(one, world.Get<CharacterController>(one) with { Radius = 0.3f + frame % 3 * 0.05f });
            if (frame % 38 == 16) world.Despawn(one);
            if (frame % 38 == 20) Walker(world, new Vector3(-2f, 1.5f, 1f));
        },
        ["moving platforms with things on them"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                Walker(world, new Vector3(0f, 1.6f, 0f));
                for (var i = 0; i < 3; i++) Box(world, new Vector3(i - 1f, 1.3f, 1.5f), 0.3f);
                Box(world, new Vector3(0f, 0.5f, 0.5f), 2f, RigidBodyKind.Kinematic);
                return;
            }
            var lift = Bodies(world).Find(body => world.Get<RigidBody>(body).Kind == RigidBodyKind.Kinematic);
            var at = world.Get<Transform>(lift);
            world.Set(lift, at with { Translation = at.Translation + new Vector3(0.02f, frame / 20 % 2 == 0 ? 0.03f : -0.03f, 0f), Rotation = Quaternion.CreateFromAxisAngle(Vector3.UnitY, frame * 0.01f) });
            if (frame % 45 == 30) PhysicsStep.Teleport(world, lift, new Vector3(0f, 0.5f, 0.5f));
        },
        ["platforms that let through from below"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                Walker(world, new Vector3(0f, 0.9f, 0f));
                Box(world, new Vector3(0f, 2.2f, 0f), 0.4f, RigidBodyKind.Static);
                Box(world, new Vector3(0.3f, 4f, 0f), 0.3f);
                return;
            }
            var walker = Walkers(world)[0];
            var platform = Bodies(world)[1];
            var above = world.Get<Transform>(walker).Translation.Y > 3.4f;
            var collider = world.Get<Collider>(platform);
            var mask = above ? uint.MaxValue : ~2u;
            if (collider.Mask != mask) world.Set(platform, collider with { Mask = mask });
            world.Set(walker, new CharacterMove { Velocity = new Vector3(0f, 9f, 0f), Flags = frame % 50 == 5 ? CharacterMoveFlags.Jump : 0 });
        },
        ["bodies, joints and characters in a plane"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                world.Spawn(new Transform(new Vector3(0f, -0.5f, 0f)), new RigidBody2D(), new Collider2D { Shape = ColliderShape2DKind.Box, HalfExtents = new(50f, 0.5f) });
                var last = Entity.None;
                for (var i = 0; i < 6; i++)
                {
                    var body = world.Spawn(new Transform(new Vector3(i * 0.7f, 1f + i, i)), new RigidBody2D { Kind = RigidBodyKind.Dynamic },
                        new Collider2D { Shape = (ColliderShape2DKind)(i % 3), HalfExtents = new(0.3f), Radius = 0.3f, HalfHeight = 0.2f, Flags = ColliderFlags.Events });
                    if (i > 3) world.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Hinge, BodyA = last, BodyB = body, AnchorA = new(0f, 0.5f, 0f), AnchorB = new(0f, -0.5f, 0f), AxisA = Vector3.UnitZ, AxisB = Vector3.UnitZ });
                    last = body;
                }
                world.Spawn(new Transform(new Vector3(-2f, 1f, 5f)), new CharacterController2D());
                return;
            }
            List<Entity> flat = [], heroes = [];
            foreach (var (entity, body) in Query<RigidBody2D>.In(world)) if (body.Kind == RigidBodyKind.Dynamic) flat.Add(entity);
            foreach (var (entity, _) in Query<CharacterController2D>.In(world)) heroes.Add(entity);
            world.Set(heroes[0], new CharacterMove2D { Velocity = new Vector2(frame / 25 % 2 == 0 ? 3f : -3f, 5f), Flags = frame % 20 == 9 ? CharacterMoveFlags.Jump : 0 });
            var one = flat[(int)(frame % (uint)flat.Count)];
            if (frame % 8 == 3) world.Set(one, new ExternalImpulse2D { Linear = new Vector2(100f, 400f), Angular = 20f });
            if (frame % 12 == 5) world.Set(one, new Velocity2D { Linear = new Vector2(-2f, 3f) });
            if (frame % 30 == 17) world.Despawn(one);
        },
        ["sensors that things go in and out of"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                Walker(world, new Vector3(-2f, 0.9f, 0f));
                world.Spawn(new Transform(new Vector3(0f, 1f, 0f)), new RigidBody(), new Collider { HalfExtents = new(1f), Flags = ColliderFlags.Sensor });
                for (var i = 0; i < 4; i++)
                    world.Spawn(new Transform(new Vector3(i * 0.7f - 1f, 2f + i, 0f)), new RigidBody { Kind = RigidBodyKind.Dynamic }, new Collider { HalfExtents = new(0.25f), Flags = ColliderFlags.Events });
                return;
            }
            world.Set(Walkers(world)[0], new CharacterMove { Velocity = new Vector3(frame / 30 % 2 == 0 ? 4f : -4f, 0f, 0f) });
            if (frame % 12 == 5) world.Set(Moving(world)[(int)(frame % 4)], new Velocity { Linear = Side(frame) * 5f + new Vector3(0f, 4f, 0f) });
            if (frame % 40 == 33) PhysicsStep.Teleport(world, Moving(world)[0], new Vector3(0f, 1f, 0f));
        },
        ["volumes that pull, slow down, block and hurt"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                world.Spawn(new Transform(new Vector3(0f, 2f, 0f)), new Volume { HalfExtents = new(3f), BlendRadius = 1f }, new PhysicsVolume { GravityScale = 0.3f, LinearDrag = 2f, Acceleration = new(4f, 0f, 1f), AngularDrag = 1f });
                world.Spawn(new Transform(new Vector3(3f, 1f, 0f)), new Volume { HalfExtents = new(0.5f, 2f, 3f) }, new BlockingVolume());
                world.Spawn(new Transform(new Vector3(0f, 1f, 0f)), new Volume { HalfExtents = new(1.5f) }, new TriggerVolume { Cooldown = 0.4f });
                world.Spawn(new Transform(new Vector3(0f, 0f, 2f)), new Volume { HalfExtents = new(2f, 1f, 1f) }, new KillVolume { DamagePerSecond = 7f });
                for (var i = 0; i < 6; i++) world.Set(Box(world, new Vector3(i % 3 - 1f, 1f + i, i % 2), 0.3f), new VolumeTarget());
                world.Set(Walker(world, new Vector3(-3f, 0.9f, 0f)), new VolumeTarget());
                return;
            }
            world.Set(Walkers(world)[0], new CharacterMove { Velocity = Side(frame / 20) * 3f });
            List<Entity> volumes = [];
            foreach (var (entity, _) in Query<Volume>.In(world)) volumes.Add(entity);
            var one = volumes[(int)(frame / 10 % 4)];
            if (frame % 10 == 7) world.Set(one, world.Get<Volume>(one) with { Flags = world.Get<Volume>(one).Flags ^ VolumeFlags.Enabled });
            if (frame % 9 == 4) world.Set(Moving(world)[(int)(frame % 6)], new Velocity { Linear = Side(frame) * 4f + new Vector3(0f, 5f, 0f), Angular = Side(frame + 1) * 5f });
        },
        ["scenes that come and go"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                for (var i = 0; i < 3; i++) Box(world, new Vector3(i, 5f, 0f), 0.3f);
            }
            List<Entity> instances = [];
            world.Query(new QuerySpec([QueryTerm.Read(SceneComponents.SceneInstance)])).ForEach((entity, _) => instances.Add(entity));
            if (frame % 25 == 24) foreach (var instance in instances) world.Despawn(instance);
            if (frame % 25 is 4 or 15) world.Spawn(SceneComponents.SceneInstance.Init(("scene", world.GetObjectResource<AssetStore>(AssetStore.Resource)!.Load(Scenes[frame / 4 % 2]))));
        },
        ["a heap at rest that a volume wakes up"] = static (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                for (var i = 0; i < 14; i++) Box(world, new Vector3(i % 3 * 0.55f, 0.3f + i / 3 * 0.62f, i % 2 * 0.3f), 0.3f);
                world.Spawn(new Transform(new Vector3(0f, 1f, 0f)), new Volume { HalfExtents = new(4f), Flags = 0 }, new PhysicsVolume { Acceleration = new(3f, 6f, 1f) });
            }
            if (frame is 20 or 24) for (var i = 0; i < 3; i++) world.Despawn(Moving(world)[i * 3 + 1]);
            if (frame is 22 or 26) for (var i = 0; i < 3; i++) Box(world, new Vector3(i * 0.7f, 3f, 0.2f), 0.3f);
            if (frame == 330) foreach (var (entity, volume) in Query<Volume>.In(world)) world.Set(entity, volume with { Flags = volume.Flags ^ VolumeFlags.Enabled });
        },
    };

    private static Entity Walker(World world, Vector3 at) => world.Spawn(new Transform(at), new CharacterController { Radius = 0.3f, HalfHeight = 0.6f });

    private static List<Entity> Walkers(World world)
    {
        List<Entity> walkers = [];
        foreach (var (entity, _) in Query<CharacterController>.In(world)) walkers.Add(entity);
        return walkers;
    }

    private static List<Entity> Joints(World world)
    {
        List<Entity> joints = [];
        foreach (var (entity, _) in Query<PhysicsJoint>.In(world)) joints.Add(entity);
        return joints;
    }

    /// <summary>The bodies, in the order they were made.</summary>
    private static List<Entity> Bodies(World world)
    {
        List<Entity> bodies = [];
        foreach (var (entity, _) in Query<RigidBody>.In(world)) bodies.Add(entity);
        bodies.Sort(static (a, b) => a.Raw.CompareTo(b.Raw));
        return bodies;
    }

    /// <summary>The dynamic bodies, in the order they were made.</summary>
    private static List<Entity> Moving(World world) => Bodies(world).FindAll(body => world.Get<RigidBody>(body).Kind == RigidBodyKind.Dynamic);

    public static TheoryData<string, int> EachGameAndHowFarItGoesBack()
    {
        var data = new TheoryData<string, int>();
        foreach (var game in Games.Keys)
            foreach (var back in new[] { 1, 7, 16 }) data.Add(game, back);
        return data;
    }

    [Theory]
    [MemberData(nameof(EachGameAndHowFarItGoesBack))]
    public Task AGameThatGoesBackPlaysTheSame(string game, int back) => GoesBackAsync(back, game.Contains("at rest") ? 360 : 100, Games[game]);

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(16)]
    public Task FiguresThatGoLimpAndGetUp(int back) => GoesBackAsync(back, 150, () =>
    {
        RagdollFigure? first = null, second = null;
        return (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                (first, second) = (RagdollFigure.Stand(world), RagdollFigure.Stand(world, new Vector3(1.5f, 0f, 0f), 1.2f));
                Box(world, new Vector3(0.4f, 3f, 0.2f), 0.3f);
            }
            if (world.Alive(second!.Player) && frame % 10 == 5) world.Set(second.Player, new CharacterMove { Velocity = Side(frame) * 2f });
            if (frame == 6) first!.GoLimp(new Vector3(1f, 2f, 3f));
            if (frame == 25) second.GoLimp();
            if (frame == 31) world.Spawn(new PhysicsJoint { Kind = PhysicsJointKind.Point, BodyB = first!.Joints["left_forearm"], AnchorA = new(0f, 1.5f, 0f), Flags = PhysicsJointFlags.FixedToWorld });
            if (frame == 50) world.Set(first!.Joints["head"], world.Get<RagdollPart>(first.Joints["head"]) with { Mass = 9f });
            if (frame == 60) world.Despawn(Joints(world)[0]);
            if (frame == 64) first!.Recover();
            if (frame == 73) first!.GoLimp(new Vector3(0f, 1f, -2f));
            if (frame == 90)
            {
                first!.Recover();
                world.Set(first.Figure, world.Get<Ragdoll>(first.Figure) with { Friction = 9f });
            }
            if (frame == 100) world.Despawn(second.Player);
        };
    }, AnimationPlugin.Instance, VrmPlugin.Instance, RagdollPlugin.Plugin);

    [Fact]
    public Task AFigureOnAnotherIsShownAfterItAlsoWhenOneBeforeBothGotUp() => GoesBackAsync(16, 90, () =>
    {
        RagdollFigure? other = null, horse = null, rider = null;
        return (world, frame) =>
        {
            if (frame == 1)
            {
                Floor(world);
                (other, horse, rider) = (RagdollFigure.Stand(world), RagdollFigure.Stand(world, new Vector3(3f, 0f, 0f)), RagdollFigure.Stand(world, new Vector3(6f, 0f, 0f)));
                world.Set(rider.Figure, new ChildOf(horse.Joints["torso"]));
                world.Despawn(rider.Player);
            }
            if (frame == 2) other!.GoLimp();
            if (frame == 5) horse!.GoLimp(new Vector3(1f, 0f, 2f));
            if (frame == 8) other!.Recover();
            if (frame == 50) rider!.GoLimp(new Vector3(0f, 1f, 1f));
        };
    }, AnimationPlugin.Instance, VrmPlugin.Instance, RagdollPlugin.Plugin);

    [Theory]
    [InlineData(1)]
    [InlineData(7)]
    [InlineData(16)]
    public Task AgentsWhoseNavMeshIsBakedAnew(int back) => GoesBackAsync(back, 150, () => static (world, frame) =>
    {
        if (frame == 1)
        {
            Floor(world);
            for (var i = 0; i < 5; i++) Box(world, new Vector3(i % 2 * 2f, 0.5f, i * 2f - 4f), 0.9f, RigidBodyKind.Static);
            for (var i = 0; i < 4; i++)
            {
                var agent = i < 2 ? Walker(world, new Vector3(i * 2f - 4f, 0.92f, -6f)) : world.Spawn(new Transform(new Vector3(i * 2f - 4f, 0f, -6f)));
                world.Set(agent, new NavAgent { Target = new(4f - i, 0f, 6f), Active = true });
            }
        }
        List<Entity> agents = [];
        foreach (var (entity, _) in Query<NavAgent>.In(world)) agents.Add(entity);
        if (frame is 3 or 60) NavPlugin.BakeFromWorld(world, new NavBakeParams(CellSize: 0.5f));
        if (frame == 58) world.Set(Bodies(world)[2], world.Get<Transform>(Bodies(world)[2]) with { Translation = new Vector3(3f, 0.5f, 3f) });
        if (frame % 40 == 21) world.Set(agents[(int)(frame % 4)], new NavAgent { Target = Side(frame) * 5f, Active = true });
        if (frame % 40 == 35) world.Set(agents[(int)(frame % 4)], new NavAgent());
        if (frame == 90) PhysicsStep.Teleport(world, agents[0], new Vector3(0f, 0.92f, 7f));
        if (frame == 120) world.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)!.Mesh = null;
    }, NavPlugin.Instance);

    [Theory]
    [InlineData(1)]
    [InlineData(16)]
    public Task WhatFloatsAndSwims(int back) => GoesBackAsync(back, 120, () =>
    {
        RagdollFigure? sailor = null;
        return (world, frame) =>
        {
            if (frame == 1)
            {
                world.Spawn(new Transform(new Vector3(0f, -5f, 0f)), new Volume { HalfExtents = new(20f, 5f, 20f) }, new Water { WaveHeight = 0.6f });
                for (var i = 0; i < 5; i++)
                    world.Spawn(new Transform(new Vector3(i * 1.5f, 1f, 0f)), new RigidBody { Kind = RigidBodyKind.Dynamic }, new Collider { Shape = (ColliderShapeKind)(i % 4), HalfExtents = new(0.4f), Density = 200f + i * 150f });
                Walker(world, new Vector3(0f, 0.5f, 3f));
                sailor = RagdollFigure.Stand(world, new Vector3(0f, 0.5f, -3f));
            }
            if (frame == 8) sailor!.GoLimp(new Vector3(1f, 0f, 0f));
            if (frame == 70) sailor!.Recover();
            if (frame % 10 == 4) world.Set(Walkers(world)[0], new CharacterMove { Velocity = Side(frame) * 2f });
            if (frame % 30 == 20) world.Set(Moving(world)[0], new Velocity { Linear = new Vector3(0f, -6f, 1f) });
            if (frame == 50) world.Despawn(Moving(world)[2]);
        };
    }, RenderPlugins.Default, AnimationPlugin.Instance, VrmPlugin.Instance, RagdollPlugin.Plugin, WaterPlugin.Instance);

    [Fact]
    public async Task AnImageThatIsDisposedLeavesTheOthersAsTheyAre()
    {
        await using var app = await StartAsync(Games["bodies made and removed"], []);
        List<StepImage> images = [];
        List<string> shown = [];
        for (var i = 0; i < 40; i++)
        {
            images.Add(app.Capture());
            app.Step(1.0 / 60);
            shown.Add(Shown(app));
        }
        foreach (var i in new[] { 9, 10, 25 }) images[i].Dispose();
        // They take the memory of those that went.
        var (_, last, _) = (app.Capture(), app.Capture(), app.Capture());
        Assert.Throws<ObjectDisposedException>(() => app.GoBack(images[10]));

        foreach (var back in new[] { 24, 8, 11, 26, 8 })
        {
            app.GoBack(images[back]);
            app.Step(1.0 / 60);
            Assert.Equal(shown[back], Shown(app));
        }
        app.GoBack(last);
        Assert.Equal(shown[^1], Shown(app));
    }

    /// <summary>As who tries out what fits where, and takes it back.</summary>
    [Fact]
    public void WhatIsMadeAndTakenBackLeavesNothingBehind()
    {
        using var world = new JoltPhysicsWorld(new PhysicsWorldOptions(MaxBodies: 256, WorkerThreads: 1));
        world.Step(1f / 60f);
        var empty = world.Capture();
        for (var i = 1u; i <= 10_000u; i++)
        {
            Assert.NotEqual(PhysicsConstants.NoBodyHandle, world.CreateBody(new Entity(i), new RigidBodyDesc(
                RigidBodyKind.Static, false, new(i % 50, 0f, 0f), Quaternion.Identity, Vector3.Zero, Vector3.Zero, 0f, RigidBodyFlags.None,
                BodyDynamicProperties.Default, SurfaceMaterial.Default, QueryShape.Sphere(0.4f))));
            if (i % 40 == 0) world.GoBack(empty);
        }
        world.Step(1f / 60f);
        Assert.Null(world.Raycast(new(0f, 10f, 0f), -Vector3.UnitY, 20f));
    }

    /// <summary>Any of these orders once made Jolt run out of room and end the process.</summary>
    [Fact]
    public void BodiesComeAndGoByTheHundredWithAndWithoutSteps()
    {
        const int Most = 512;
        var random = new Random(1);
        using var world = new JoltPhysicsWorld(new PhysicsWorldOptions(MaxBodies: Most, WorkerThreads: 1));
        var (there, next) = (new List<uint>(), 1u);
        var images = new List<(object Image, uint[] There)>();
        for (var round = 0; round < 6000; round++)
        {
            switch (random.Next(8))
            {
                case 0 or 1:
                    var stay = random.Next(2) * random.Next(there.Count + 1);
                    foreach (var body in there.Skip(stay)) world.DestroyBody(new Entity(body));
                    there.RemoveRange(stay, there.Count - stay);
                    break;
                case 2 or 3:
                    for (var i = random.Next(3) == 0 ? Most : random.Next(Most); i > 0 && there.Count < Most; i--)
                    {
                        there.Add(next);
                        Assert.NotEqual(PhysicsConstants.NoBodyHandle, world.CreateBody(new Entity(next++), new RigidBodyDesc(
                            RigidBodyKind.Static, false, new(random.Next(100), 0f, random.Next(100)), Quaternion.Identity, Vector3.Zero, Vector3.Zero, 0f, RigidBodyFlags.None,
                            BodyDynamicProperties.Default, SurfaceMaterial.Default, QueryShape.Sphere(0.4f))));
                    }
                    break;
                case 4:
                    if (images.Count == 6)
                    {
                        ((IDisposable)images[0].Image).Dispose();
                        images.RemoveAt(0);
                    }
                    images.Add((world.Capture(), [.. there]));
                    break;
                case 5 or 6 when images.Count > 0:
                    var (image, was) = images[random.Next(images.Count)];
                    world.GoBack(image);
                    there = [.. was];
                    break;
                case 7 when random.Next(4) == 0:
                    world.Step(1f / 60f);
                    break;
            }
        }
        // One more than there may be is refused, and what is there is found.
        while (there.Count < Most)
        {
            there.Add(next);
            world.CreateBody(new Entity(next++), Standing(there.Count));
        }
        Assert.Equal(PhysicsConstants.NoBodyHandle, world.CreateBody(new Entity(next), Standing(0)));
        Assert.Equal(there.Select(static body => (ulong)body).Order(), world.OverlapShape(QueryShape.Box(300f, 300f, 300f), QueryPose.Identity).Select(static body => body.Raw).Order());

        static RigidBodyDesc Standing(int at) => new(
            RigidBodyKind.Static, false, new(at % 50, 5f, at / 50), Quaternion.Identity, Vector3.Zero, Vector3.Zero, 0f, RigidBodyFlags.None,
            BodyDynamicProperties.Default, SurfaceMaterial.Default, QueryShape.Sphere(0.4f));
    }

    [Fact]
    public async Task OneCanLookAtTwoImagesInTurnAsOftenAsOneLikes()
    {
        await using var app = await StartAsync(static (world, frame) =>
        {
            if (frame == 1) for (var i = 0; i < 500; i++) Box(world, new Vector3(i % 25, i / 25, 0f), 0.4f);
            if (frame == 3) foreach (var box in Moving(world)) world.Despawn(box);
        }, []);
        app.Step(1.0 / 60);
        var full = app.Capture();
        app.Step(1.0 / 60);
        app.Step(1.0 / 60);
        var empty = app.Capture();
        app.Step(1.0 / 60);
        var after = Shown(app);
        for (var i = 0; i < 1000; i++)
        {
            app.GoBack(full);
            app.GoBack(empty);
        }
        app.Step(1.0 / 60);
        Assert.Equal(after, Shown(app));
    }

    [Fact]
    public async Task TenThousandImagesOfAGameThatMakesAndRemovesThingsTakeNoMoreMemoryThanAFew()
    {
        await using var app = await StartAsync(AnythingGoes(7), []);
        var past = new Queue<StepImage>();
        ulong early = 0, late = 0;
        for (var step = 0; step < 10_000; step++)
        {
            past.Enqueue(app.Capture());
            app.Step(1.0 / 60);
            if (past.Count > 8) past.Dequeue().Dispose();
            if (step % 50 == 49) app.GoBack(past.Peek());
            var bytes = (ulong)app.World.GetObjectResource<PhysicsWorld>(PhysicsResources.World)!.GetStats().HeapBytes;
            if (step < 2000) early = Math.Max(early, bytes);
            else if (step >= 8000) late = Math.Max(late, bytes);
        }
        Assert.True(late < early + 4_000_000, $"{early} bytes at first, {late} in the end");
    }

    [Fact]
    public async Task GroundThatComesChangesAndGoes()
    {
        AssetHandle hills = default, others = default;
        await using var app = await StartAsync((world, frame) =>
        {
            Entity Ground() => world.Spawn(new Transform(), new Terrain { Heights = hills }, new RigidBody(), new Collider { Shape = ColliderShapeKind.HeightField });
            if (frame == 1)
            {
                Ground();
                for (var i = 0; i < 8; i++) Box(world, new Vector3(i * 1.5f, 6f, i % 3), 0.4f);
                Walker(world, new Vector3(3f, 7f, 5f));
                return;
            }
            Entity? ground = null;
            foreach (var (entity, _) in Query<Terrain>.In(world)) ground = entity;
            if (frame == 40) world.Set(ground!.Value, new Terrain { Heights = others });
            if (frame == 60) world.Set(ground!.Value, new Transform(new Vector3(0f, -1f, 2f)));
            if (frame == 75) world.Despawn(ground!.Value);
            if (frame == 80) Ground();
            if (frame % 10 == 4) world.Set(Walkers(world)[0], new CharacterMove { Velocity = Side(frame) * 2f });
        }, [RenderPlugins.Default, TerrainPlugin.Instance]);
        hills = app.Assets.Create("icicle.terrain:#hills", new TerrainField(128).Raise(new(4f, 3f), 25f, 5f));
        others = app.Assets.Create("icicle.terrain:#others", new TerrainField(128).Raise(new(6f, 0f), 15f, 4f));

        // The meshes of the ground are Assets that come while it plays, which a sync test does not go back over.
        string Now() => $"{Shown(app)} {app.World.AliveEntityCount}";
        List<StepImage> images = [];
        List<string> shown = [];
        for (var i = 0; i < 120; i++)
        {
            images.Add(app.Capture());
            app.Step(Deltas[i % Deltas.Length]);
            shown.Add(Now());
        }
        foreach (var back in new[] { 100, 74, 79, 59, 39, 45, 5 })
        {
            app.GoBack(images[back]);
            for (var i = back; i < 120; i++)
            {
                app.Step(Deltas[i % Deltas.Length]);
                Assert.True(shown[i] == Now(), $"Step {i + 1} after going back to {back}");
            }
        }
    }

    /// <summary>Does anything a game can do to physics, each Step something else, and the same again when the Step is played again.</summary>
    private static Action<World, uint> AnythingGoes(int seed) => (world, frame) =>
    {
        if (frame == 1)
        {
            Floor(world);
            world.Spawn(new Transform(new Vector3(0f, 3f, 0f)), new Volume { HalfExtents = new(2f, 4f, 2f), BlendRadius = 1f }, new PhysicsVolume { GravityScale = 0.5f, LinearDrag = 1f, Acceleration = new(1f, 2f, 0f) });
            for (var i = 0; i < 12; i++) Box(world, new Vector3(i % 4 * 0.8f, 1f + i * 0.4f, i % 3 * 0.8f), 0.3f);
            return;
        }
        var random = new Random(seed * 100_000 + (int)frame);
        Vector3 Somewhere() => new(random.NextSingle() * 6f - 3f, random.NextSingle() * 4f + 0.5f, random.NextSingle() * 6f - 3f);
        Entity? Any(List<Entity> from) => from.Count == 0 ? null : from[random.Next(from.Count)];
        for (var turns = random.Next(4); turns > 0; turns--)
        {
            var (bodies, joints, walkers) = (Bodies(world)[1..], Joints(world), Walkers(world));
            switch (random.Next(16))
            {
                case 0 or 1 when bodies.Count < 40:
                    world.Spawn(new Transform(Somewhere()), new RigidBody { Kind = (RigidBodyKind)random.Next(3) }, new Collider
                    {
                        Shape = (ColliderShapeKind)random.Next(4), HalfExtents = new(0.3f), Radius = 0.3f, HalfHeight = 0.2f,
                        Restitution = random.NextSingle(), Flags = (ColliderFlags)(random.Next(8) == 0 ? 1 : random.Next(2) * 2),
                    });
                    return;
                case 2 when Any(bodies) is { } body: world.Despawn(body); return;
                case 3 or 4 when Any(bodies) is { } a && Any(bodies) is { } b && a != b && joints.Count < 12:
                    world.Spawn(new PhysicsJoint
                    {
                        Kind = (PhysicsJointKind)random.Next(5), BodyA = a, BodyB = b, AnchorA = new(0.4f, 0f, 0f), AnchorB = new(-0.4f, 0f, 0f),
                        MotorMaxForce = 300f, MotorTarget = 2f, SpringFrequency = random.Next(2) * 3f, Flags = (PhysicsJointFlags)(random.Next(2) * 4),
                    });
                    return;
                case 5 when Any(joints) is { } joint: world.Despawn(joint); return;
                case 6 when Any(joints) is { } joint: world.Set(joint, world.Get<PhysicsJoint>(joint) with { MotorTarget = random.NextSingle() * 4f - 2f }); break;
                case 7 when walkers.Count < 4: Walker(world, Somewhere() + Vector3.UnitY); return;
                case 8 when Any(walkers) is { } walker && random.Next(4) == 0: world.Despawn(walker); return;
                case 9 or 10 when Any(walkers) is { } walker: world.Set(walker, new CharacterMove { Velocity = Somewhere() * 1.5f, Flags = (CharacterMoveFlags)random.Next(2) }); break;
                case 11 when Any(bodies) is { } body: world.Set(body, new Velocity { Linear = Somewhere() * 2f, Angular = Somewhere() }); break;
                case 12 when Any(bodies) is { } body: world.Set(body, world.Get<Transform>(body) with { Translation = Somewhere() }); break;
                case 13 when Any(bodies) is { } body: PhysicsStep.Teleport(world, body, Somewhere()); break;
                case 14 when Any(bodies) is { } body: world.Set(body, new ExternalImpulse { Linear = Somewhere() * 200f }); return;
                case 15 when Any(bodies) is { } body: world.Set(body, world.Get<Collider>(body) with { HalfExtents = new(0.2f + random.NextSingle() * 0.3f) }); break;
            }
        }
    };

    [Theory]
    [InlineData(1, 1)]
    [InlineData(2, 7)]
    [InlineData(3, 16)]
    [InlineData(4, 5)]
    [InlineData(5, 11)]
    public Task AnythingAGameDoesCanBePlayedAgain(int seed, int back) => GoesBackAsync(back, 300, AnythingGoes(seed));
}
