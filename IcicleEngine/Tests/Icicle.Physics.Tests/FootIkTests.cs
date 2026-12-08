using System.Numerics;
using Icicle.Core;
using Icicle.Physics;
using Icicle.Physics.Jolt;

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
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, AnimationPlugin.Instance, VrmPlugin.Instance, (JoltPhysicsPlugin.Instance, cfg)],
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
            [TransformPlugin.Instance, VolumePlugin.Instance, AnimationPlugin.Instance, VrmPlugin.Instance, JoltPhysicsPlugin.Instance],
            ambiguity: AmbiguityPolicy.Error);

        var postUpdate = assembled.ScheduleReport.Schedules.Single(s => s.Id == CoreSchedules.PostUpdate);
        var order = postUpdate.Systems.Select(s => s.Id).ToList();
        var footIdx = order.IndexOf(FootIk.SystemId);
        var twoBoneIdx = order.IndexOf(AnimationPlugin.TwoBoneIkSystemId);
        var fabrikIdx = order.IndexOf(AnimationPlugin.FabrikIkSystemId);
        var lookAtIdx = order.IndexOf("icicle.vrm.lookAt");

        Assert.True(footIdx >= 0 && twoBoneIdx > footIdx);
        Assert.True(fabrikIdx > twoBoneIdx);
        Assert.True(lookAtIdx > fabrikIdx);
        Assert.All(assembled.ScheduleReport.Schedules, s => Assert.Empty(s.Ambiguities));
    }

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
    public async Task FootIkSkipsCleanlyWhenInputsAreNonFiniteWithoutPollutingTransforms()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0.1f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(2f, 0.25f, 2f))));

        var root = w.Spawn(CoreComponents.Transform.Init(("translation", Vec3(0f, 1.2f, 0f))));
        var knee = w.Spawn(CoreComponents.ChildOf.Init(("parent", root)), CoreComponents.Transform.Init(("translation", Vec3(0f, -0.6f, 0f))));
        var ankle = w.Spawn(CoreComponents.ChildOf.Init(("parent", knee)), CoreComponents.Transform.Init(("translation", Vec3(0f, -0.6f, 0f))));

        var ik = w.Spawn(PhysicsComponents.FootIk.Init(
            ("rayOriginOffset", 0.5f),
            ("rayDistance", 1.2f),
            ("footHeightOffset", float.NaN),
            ("maxWeight", float.NaN),
            ("enabled", true)));
        w.Insert(ik, AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", root), ("midJoint", knee), ("endJoint", ankle),
            ("polePos", Vec3(0f, 0.6f, 2f)), ("weight", 1f), ("enabled", true)));

        app.Step(1.0 / 60.0);

        Assert.True(w.TryGet(ik, AnimationComponents.TwoBoneIk, out var tb));
        Assert.Equal(0f, tb.Weight, 4);
        Assert.True(float.IsFinite(tb.TargetPos.X) && float.IsFinite(tb.TargetPos.Y) && float.IsFinite(tb.TargetPos.Z));
        foreach (var e in new[] { root, knee, ankle })
        {
            var rot = (float[])w.Get(e, CoreComponents.Transform)!["rotation"]!;
            foreach (var v in rot) Assert.True(float.IsFinite(v), $"Non-finite rotation {v}");
        }
    }
}
