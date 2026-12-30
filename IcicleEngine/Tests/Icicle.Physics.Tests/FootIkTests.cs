using System.Numerics;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;
using Icicle.Vrm;

namespace Icicle.Physics.Tests;

public sealed class FootIkTests
{
    private static async Task<App> StartAppAsync(AppMode mode = AppMode.Play)
    {
        var cfg = new System.Text.Json.Nodes.JsonObject
        {
            ["interpolate"] = false,
            ["workerThreads"] = 0,
        };
        var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, AnimationPlugin.Instance, VrmPlugin.Instance, (JoltPhysicsPlugin.Instance, cfg), FootIkPlugin.Plugin],
            Mode: mode,
            ExecutorMode: ExecutorMode.Single,
            Ambiguity: AmbiguityPolicy.Error));
        await app.StartAsync();
        return app;
    }

    private static float[] Vec3(float x, float y, float z) => [x, y, z];

    private static Vector3 WorldPos(World world, Entity e)
    {
        var m = (float[])world.Get(e, CoreComponents.GlobalTransform)!["matrix"]!;
        return new Vector3(m[3], m[7], m[11]);
    }

    [Fact]
    public void PhysicsAndPoseScheduleHasZeroAmbiguityAndPlacesFootIkBeforeTwoBoneIk()
    {
        var assembled = App.Assemble(
            [TransformPlugin.Instance, VolumePlugin.Instance, AnimationPlugin.Instance, VrmPlugin.Instance, JoltPhysicsPlugin.Instance, FootIkPlugin.Plugin, RagdollPlugin.Plugin],
            ambiguity: AmbiguityPolicy.Error);

        var postUpdate = assembled.ScheduleReport.Schedules.Single(s => s.Id == CoreSchedules.PostUpdate);
        var order = postUpdate.Systems.Select(s => s.Id).ToList();
        var footIdx = order.IndexOf(FootIkPlugin.SystemId);
        var twoBoneIdx = order.IndexOf(AnimationPlugin.TwoBoneIkSystemId);
        var fabrikIdx = order.IndexOf(AnimationPlugin.FabrikIkSystemId);
        var lookAtIdx = order.IndexOf("icicle.vrm.lookAt");

        Assert.True(footIdx >= 0 && twoBoneIdx > footIdx);
        Assert.True(fabrikIdx > twoBoneIdx);
        var limpIdx = order.IndexOf("icicle.ragdoll.pose");
        Assert.True(limpIdx > fabrikIdx);
        Assert.True(lookAtIdx > limpIdx);
        Assert.All(assembled.ScheduleReport.Schedules, s => Assert.Empty(s.Ambiguities));
    }

    [Fact]
    public void FiguresFallLimpInAGameWithoutVrm() =>
        Assert.DoesNotContain(App.Assemble([JoltPhysicsPlugin.Instance, RagdollPlugin.Plugin], ambiguity: AmbiguityPolicy.Error).Resolution.Plugins, static p => p.Plugin.Name.StartsWith("icicle.vrm", StringComparison.Ordinal));

    [Fact]
    public void PhysicsRunsWithoutAnimation() =>
        Assert.DoesNotContain(App.Assemble([JoltPhysicsPlugin.Instance]).Resolution.Plugins, static p => p.Plugin.Name == "icicle.animation");

    [Fact]
    public async Task FootIkPlantsFootOnSteppedFloorAndDropsWeightOnMissOrLayerMismatch()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        // Static stepped box: center (0, 0.1, 0), halfExtents (1.0, 0.25, 1.0) => top surface at y = 0.35m for x in [-1, 1].
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0.1f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(
                ("shape", "box"),
                ("halfExtents", Vec3(1.0f, 0.25f, 1.0f)),
                ("layers", 1u << 2)));

        // Leg chain: hip (0, 1.2, 0) -> knee (0, 0.6, 0) -> ankle (0, 0.0, 0) (two 0.6m bones).
        var root = w.Spawn(CoreComponents.Transform.Init(("translation", Vec3(0f, 1.2f, 0f))));
        var knee = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", root)),
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.6f, 0f))));
        var ankle = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", knee)),
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.6f, 0f))));

        // FootIk requires icicle.TwoBoneIk automatically.
        var ik = w.Spawn(PhysicsComponents.FootIk.Init(
            ("rayOriginOffset", 0.5f),
            ("rayDistance", 1.2f),
            ("footHeightOffset", 0.05f),
            ("layerMask", 1u << 2),
            ("maxWeight", 1.0f),
            ("enabled", true)));
        Assert.NotNull(w.Get(ik, AnimationComponents.TwoBoneIk));

        // Assign leg joints and a dummy targetEntity that FootIk must clear on hit.
        var dummyTarget = w.Spawn(CoreComponents.Transform.Init(("translation", Vec3(5f, 5f, 5f))));
        w.Insert(ik, AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", root),
            ("midJoint", knee),
            ("endJoint", ankle),
            ("targetEntity", dummyTarget),
            ("polePos", Vec3(0f, 0.6f, 2f)),
            ("weight", 0f),
            ("enabled", true)));

        // Step 1/60s builds static collider in FixedUpdate, then FootIk + TwoBoneIk run in PostUpdate.
        app.Step(1.0 / 60.0);

        Assert.True(w.TryGet(ik, AnimationComponents.TwoBoneIk, out var tb));
        Assert.Equal(Entity.None, tb.TargetEntity);
        Assert.Equal(1.0f, tb.Weight, 4);
        Assert.Equal(0.40f, tb.TargetPos.Y, 3); // 0.35 top + 0.05 footHeightOffset

        var anklePos = WorldPos(w, ankle);
        Assert.True(Vector3.Distance(anklePos, new Vector3(0f, 0.40f, 0f)) < 1e-3f, $"Ankle at {anklePos}, expected y=0.40");

        // Layer mask mismatch => raycast misses => TwoBoneIk.weight drops to 0.
        var footRec = w.Get(ik, PhysicsComponents.FootIk)!;
        footRec["layerMask"] = 1u << 5;
        w.Insert(ik, PhysicsComponents.FootIk, footRec);
        app.Step(1.0 / 60.0);
        Assert.True(w.TryGet(ik, AnimationComponents.TwoBoneIk, out tb));
        Assert.Equal(0f, tb.Weight, 4);

        // Move leg over empty air (x = 5.0) with matching mask => raycast misses => weight = 0.
        footRec["layerMask"] = PhysicsConstants.AllLayers;
        w.Insert(ik, PhysicsComponents.FootIk, footRec);
        w.Insert(root, CoreComponents.Transform.Init(("translation", Vec3(5f, 1.2f, 0f))));
        app.Step(1.0 / 60.0);
        Assert.True(w.TryGet(ik, AnimationComponents.TwoBoneIk, out tb));
        Assert.Equal(0f, tb.Weight, 4);
    }

    [Fact]
    public async Task AFootIsLetGoWhenItsFootIkIsSwitchedOff()
    {
        await using var app = await StartAppAsync();
        var w = app.World;
        w.Spawn(new Transform(new(0f, 0.1f, 0f)), new RigidBody { Kind = RigidBodyKind.Static }, new Collider { HalfExtents = new(1f, 0.25f, 1f) });
        var hip = w.Spawn(new Transform(new(0f, 1.2f, 0f)));
        var knee = w.Spawn(new ChildOf(hip), new Transform(new(0f, -0.6f, 0f)));
        var ankle = w.Spawn(new ChildOf(knee), new Transform(new(0f, -0.6f, 0f)));
        var ik = w.Spawn(new FootIk(), new TwoBoneIk { RootJoint = hip, MidJoint = knee, EndJoint = ankle, PolePos = new(0f, 0.6f, 2f) });
        app.Step(1.0 / 60.0);
        Assert.Equal(1f, w.Get<TwoBoneIk>(ik).Weight);

        w.Set(ik, w.Get<FootIk>(ik) with { Enabled = false });
        app.Step(1.0 / 60.0);
        Assert.Equal(0f, w.Get<TwoBoneIk>(ik).Weight);
    }

    [Theory]
    [InlineData("rayOriginOffset")]
    [InlineData("rayDistance")]
    [InlineData("footHeightOffset")]
    [InlineData("maxWeight")]
    public async Task FootIkFailsTheStepOnANonFiniteSettingWithoutTouchingItsTwoBoneIk(string field)
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        var root = w.Spawn(CoreComponents.Transform.Init(("translation", Vec3(0f, 1.2f, 0f))));
        var knee = w.Spawn(CoreComponents.ChildOf.Init(("parent", root)), CoreComponents.Transform.Init(("translation", Vec3(0f, -0.6f, 0f))));
        var ankle = w.Spawn(CoreComponents.ChildOf.Init(("parent", knee)), CoreComponents.Transform.Init(("translation", Vec3(0f, -0.6f, 0f))));
        var ik = w.Spawn(PhysicsComponents.FootIk.Init((field, float.NaN)));
        w.Insert(ik, AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", root), ("midJoint", knee), ("endJoint", ankle),
            ("polePos", Vec3(0f, 0.6f, 2f)), ("weight", 0.5f)));

        var ex = Assert.Throws<InvalidOperationException>(() => app.Step(1.0 / 60.0));

        Assert.Contains($"FootIk on {ik} has a non-finite {field}.", ex.Message);
        Assert.True(w.TryGet(ik, AnimationComponents.TwoBoneIk, out var tb));
        Assert.Equal(0.5f, tb.Weight);
    }

    [Fact]
    public async Task FootIkExcludesCharacterSelfCollidersOnRootAndJoints()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        // Ground surface at y = 0.25m (center y = 0.0, halfHeight = 0.25).
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0.0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(
                ("shape", "box"),
                ("halfExtents", Vec3(2.0f, 0.25f, 2.0f))));

        // Character root carrying a capsule collider enclosing pelvis and legs (spanning y = [0.0, 1.8]).
        var characterRoot = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0.9f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "kinematic")),
            PhysicsComponents.Collider.Init(
                ("shape", "capsule"),
                ("radius", 0.35f),
                ("halfHeight", 0.55f)));

        // Leg chain parented under characterRoot: hip (0, 1.2, 0) -> knee (0, 0.6, 0) -> ankle (0, 0.0, 0).
        var hip = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", characterRoot)),
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0.3f, 0f))));
        var knee = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", hip)),
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.6f, 0f))));
        var ankle = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", knee)),
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.6f, 0f))));

        // FootIk host entity also parented under characterRoot.
        var ik = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", characterRoot)),
            PhysicsComponents.FootIk.Init(
                ("rayOriginOffset", 0.5f),
                ("rayDistance", 1.2f),
                ("footHeightOffset", 0.05f),
                ("layerMask", PhysicsConstants.AllLayers),
                ("maxWeight", 1.0f),
                ("enabled", true)));
        w.Insert(ik, AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", hip),
            ("midJoint", knee),
            ("endJoint", ankle),
            ("polePos", Vec3(0f, 0.6f, 2f)),
            ("weight", 0f),
            ("enabled", true)));

        app.Step(1.0 / 60.0);

        // Must hit the ground at y = 0.25 (+ 0.05 offset = 0.30), NOT self-hit at ray origin y = 0.50 (+ 0.05 = 0.55).
        Assert.True(w.TryGet(ik, AnimationComponents.TwoBoneIk, out var tb));
        Assert.Equal(1.0f, tb.Weight, 4);
        Assert.Equal(0.30f, tb.TargetPos.Y, 3);
        var anklePos = WorldPos(w, ankle);
        Assert.True(Vector3.Distance(anklePos, new Vector3(0f, 0.30f, 0f)) < 1e-3f,
            $"Ankle at {anklePos}, expected y=0.30");
    }

    [Fact]
    public async Task FootIkIgnoresSensorTriggerVolumesAboveFloor()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        // Real floor surface at y = 0.20m (center y = -0.05, halfHeight = 0.25).
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.05f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(
                ("shape", "box"),
                ("halfExtents", Vec3(2.0f, 0.25f, 2.0f))));

        // Hovering sensor trigger box whose top is at y = 0.45m (above the floor, inside the foot ray).
        var sensor = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0.35f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(
                ("shape", "box"),
                ("halfExtents", Vec3(1.0f, 0.10f, 1.0f)),
                ("flags", (uint)ColliderFlags.Sensor)));

        var hip = w.Spawn(CoreComponents.Transform.Init(("translation", Vec3(0f, 1.2f, 0f))));
        var knee = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", hip)),
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.6f, 0f))));
        var ankle = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", knee)),
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.6f, 0f))));

        var ik = w.Spawn(PhysicsComponents.FootIk.Init(
            ("rayOriginOffset", 0.5f),
            ("rayDistance", 1.2f),
            ("footHeightOffset", 0.05f),
            ("layerMask", PhysicsConstants.AllLayers),
            ("maxWeight", 1.0f),
            ("enabled", true)));
        w.Insert(ik, AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", hip),
            ("midJoint", knee),
            ("endJoint", ankle),
            ("polePos", Vec3(0f, 0.6f, 2f)),
            ("weight", 0f),
            ("enabled", true)));

        app.Step(1.0 / 60.0);

        // Sanity: the sensor is genuinely in the ray's path when sensors are included.
        var queries = w.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;
        var withSensors = queries.Raycast(new Vector3(0f, 0.5f, 0f), -Vector3.UnitY, 1.2f, PhysicsQueryFilter.All);
        Assert.True(withSensors.HasValue && withSensors.Value.Entity == sensor);

        // Must ignore the sensor at y = 0.45 and land on the real floor at y = 0.20 (+ 0.05 = 0.25).
        Assert.True(w.TryGet(ik, AnimationComponents.TwoBoneIk, out var tb));
        Assert.Equal(1.0f, tb.Weight, 4);
        Assert.Equal(0.25f, tb.TargetPos.Y, 3);
    }
}
