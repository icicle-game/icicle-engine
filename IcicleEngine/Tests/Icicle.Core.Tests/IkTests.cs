using System.Numerics;
using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class IkTests
{
    private static App CreateApp(AppMode mode = AppMode.Play, ExecutorMode exec = ExecutorMode.Single, int workers = 1) =>
        App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, AnimationPlugin.Instance, VrmPlugin.Instance],
            Mode: mode,
            ExecutorMode: exec,
            Workers: workers,
            Ambiguity: AmbiguityPolicy.Error));

    private static Vector3 WorldPos(World world, Entity e)
    {
        var m = (float[])world.Get(e, CoreComponents.GlobalTransform)!["matrix"]!;
        return new Vector3(m[3], m[7], m[11]);
    }

    private static float[] Vec3(float x, float y, float z) => [x, y, z];

    private static float[] AxisAngle(Vector3 axis, float radians)
    {
        var n = Vector3.Normalize(axis);
        var half = radians * 0.5f;
        var s = MathF.Sin(half);
        return [n.X * s, n.Y * s, n.Z * s, MathF.Cos(half)];
    }

    [Fact]
    public void ScheduleHasZeroAmbiguityAndStrictPoseOrderWithVrmAndVolume()
    {
        var assembled = App.Assemble(
            [TransformPlugin.Instance, VolumePlugin.Instance, AnimationPlugin.Instance, VrmPlugin.Instance],
            ambiguity: AmbiguityPolicy.Error);

        var report = assembled.ScheduleReport;
        var postUpdate = report.Schedules.Single(s => s.Id == CoreSchedules.PostUpdate);
        var order = postUpdate.Systems.Select(s => s.Id).ToList();
        var twoBoneIdx = order.IndexOf(AnimationPlugin.TwoBoneIkSystemId);
        var fabrikIdx = order.IndexOf(AnimationPlugin.FabrikIkSystemId);
        var lookAtIdx = order.IndexOf("icicle.vrm.lookAt");
        var springPrepIdx = order.IndexOf("icicle.vrm.springBone.prepare");
        var springIdx = order.IndexOf("icicle.vrm.springBone");

        Assert.True(twoBoneIdx >= 0 && fabrikIdx > twoBoneIdx);
        Assert.True(lookAtIdx > fabrikIdx);
        Assert.True(springPrepIdx > lookAtIdx);
        Assert.True(springIdx > springPrepIdx);
        Assert.All(report.Schedules, s => Assert.Empty(s.Ambiguities));
    }

    [Fact]
    public async Task TwoBoneIkReachesTargetHonorsPoleClampsUnreachableAndUpdatesSubtree()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var w = app.World;

        // Rotated/translated parent above rootJoint to exercise TransformUnder.
        var rig = w.Spawn(CoreComponents.Transform.Init(
            ("translation", Vec3(1f, 2f, -0.5f)),
            ("rotation", AxisAngle(Vector3.UnitY, 0.4f))));
        var root = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", rig)),
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))));
        var mid = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", root)),
            CoreComponents.Transform.Init(("translation", Vec3(0f, 1.0f, 0f))));
        var end = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", mid)),
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0.8f, 0f))));
        var tip = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", end)),
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0.2f, 0f))));

        var target = new Vector3(1f, 3.1f, -0.5f); // 1.1m directly above root (lenA=1.0, lenB=0.8)
        var polePlusZ = new Vector3(1f, 2.5f, 2.0f);
        var ikEntity = w.Spawn(AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", root),
            ("midJoint", mid),
            ("endJoint", end),
            ("targetPos", Vec3(target.X, target.Y, target.Z)),
            ("polePos", Vec3(polePlusZ.X, polePlusZ.Y, polePlusZ.Z)),
            ("weight", 1f),
            ("enabled", true)));

        app.Step(1.0 / 60.0);

        var pRoot = WorldPos(w, root);
        var pMid = WorldPos(w, mid);
        var pEnd = WorldPos(w, end);
        var pTip = WorldPos(w, tip);

        Assert.True(Vector3.Distance(pEnd, target) < 1e-3f, $"End-effector error {Vector3.Distance(pEnd, target)}");
        Assert.Equal(1.0f, Vector3.Distance(pRoot, pMid), 4);
        Assert.Equal(0.8f, Vector3.Distance(pMid, pEnd), 4);
        Assert.Equal(0.2f, Vector3.Distance(pEnd, pTip), 4); // PlaceSubtree kept tip consistent!
        Assert.True(pMid.Z > pRoot.Z + 0.3f, $"Expected +Z pole bend, got mid={pMid} vs root={pRoot}");

        // Flip pole to -Z via poleEntity -> midJoint bends to -Z while still reaching target!
        var poleEnt = w.Spawn(CoreComponents.Transform.Init(("translation", Vec3(1f, 2.5f, -3.0f))));
        var rec = w.Get(ikEntity, AnimationComponents.TwoBoneIk)!;
        rec["poleEntity"] = poleEnt;
        w.Insert(ikEntity, AnimationComponents.TwoBoneIk, rec);

        app.Step(1.0 / 60.0);
        pMid = WorldPos(w, mid);
        pEnd = WorldPos(w, end);
        Assert.True(Vector3.Distance(pEnd, target) < 1e-3f, $"End-effector error {Vector3.Distance(pEnd, target)}");
        Assert.True(pMid.Z < pRoot.Z - 0.3f, $"Expected -Z pole bend, got mid={pMid} vs root={pRoot}");

        // Unreachable target (5m away): clamps smoothly without NaN, reaches max extension ~1.8m.
        var farTarget = pRoot + new Vector3(5f, 0f, 0f);
        rec["targetPos"] = Vec3(farTarget.X, farTarget.Y, farTarget.Z);
        w.Insert(ikEntity, AnimationComponents.TwoBoneIk, rec);
        app.Step(1.0 / 60.0);
        pEnd = WorldPos(w, end);
        Assert.True(float.IsFinite(pEnd.X) && float.IsFinite(pEnd.Y) && float.IsFinite(pEnd.Z));
        Assert.InRange(Vector3.Distance(pRoot, pEnd), 1.79f, 1.801f);
        Assert.InRange(Vector3.Distance(pEnd, farTarget), 3.19f, 3.21f);

        // Too-close target (0.01m away < |1.0 - 0.8| = 0.2m): folds smoothly to ~0.2m without NaN.
        var nearTarget = pRoot + new Vector3(0f, 0.01f, 0f);
        rec["targetPos"] = Vec3(nearTarget.X, nearTarget.Y, nearTarget.Z);
        w.Insert(ikEntity, AnimationComponents.TwoBoneIk, rec);
        app.Step(1.0 / 60.0);
        pEnd = WorldPos(w, end);
        Assert.True(float.IsFinite(pEnd.X) && float.IsFinite(pEnd.Y) && float.IsFinite(pEnd.Z));
        Assert.InRange(Vector3.Distance(pRoot, pEnd), 0.19f, 0.21f);
    }

    [Fact]
    public async Task TwoBoneIkHonorsPartialWeightAndEnabledFlag()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var w = app.World;

        var root = w.Spawn(CoreComponents.Transform.Init());
        var mid = w.Spawn(CoreComponents.ChildOf.Init(("parent", root)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
        var end = w.Spawn(CoreComponents.ChildOf.Init(("parent", mid)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));

        var target = new Vector3(1.2f, 0.8f, 0f);
        var ik = w.Spawn(AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", root),
            ("midJoint", mid),
            ("endJoint", end),
            ("targetPos", Vec3(target.X, target.Y, target.Z)),
            ("weight", 0.5f),
            ("enabled", false)));

        // Disabled: pose stays untouched at (0, 2, 0).
        app.Step(1.0 / 60.0);
        Assert.True(Vector3.Distance(WorldPos(w, end), new Vector3(0f, 2f, 0f)) < 1e-4f);

        // Enabled with weight = 0.5: moves partway toward target (neither at rest nor fully at target).
        var rec = w.Get(ik, AnimationComponents.TwoBoneIk)!;
        rec["enabled"] = true;
        w.Insert(ik, AnimationComponents.TwoBoneIk, rec);
        app.Step(1.0 / 60.0);
        var halfEnd = WorldPos(w, end);
        var distToRest = Vector3.Distance(halfEnd, new Vector3(0f, 2f, 0f));
        var distToTarget = Vector3.Distance(halfEnd, target);
        Assert.True(distToRest > 0.2f && distToTarget > 0.2f, $"Expected intermediate blend, got {halfEnd}");
    }

    [Fact]
    public async Task FabrikIkConvergesFiveBoneChainPreservesBoneLengthsAndUpdatesSubtree()
    {
        await using var app = CreateApp();
        await app.StartAsync();
        var w = app.World;

        // 5-bone chain (6 joints) + 1 trailing tip child under endJoint.
        float[] boneLengths = [0.6f, 0.5f, 0.4f, 0.35f, 0.3f];
        var joints = new Entity[boneLengths.Length + 1];
        joints[0] = w.Spawn(CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))));
        for (var i = 0; i < boneLengths.Length; i++)
        {
            joints[i + 1] = w.Spawn(
                CoreComponents.ChildOf.Init(("parent", joints[i])),
                CoreComponents.Transform.Init(("translation", Vec3(0f, boneLengths[i], 0f))));
        }
        var tip = w.Spawn(
            CoreComponents.ChildOf.Init(("parent", joints[^1])),
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0.25f, 0f))));

        // Reachable target directly along initial axis (tests collinear perturbation too!).
        var targetEnt = w.Spawn(CoreComponents.Transform.Init(("translation", Vec3(0f, 1.0f, 0f))));
        var ik = w.Spawn(AnimationComponents.FabrikIk.Init(
            ("endJoint", joints[^1]),
            ("chainLength", 5u),
            ("targetEntity", targetEnt),
            ("iterations", 20u),
            ("tolerance", 0.0005f),
            ("weight", 1f),
            ("enabled", true)));

        app.Step(1.0 / 60.0);

        Assert.True(Vector3.Distance(WorldPos(w, joints[^1]), new Vector3(0f, 1.0f, 0f)) < 1e-3f);
        for (var i = 0; i < boneLengths.Length; i++)
        {
            var actualLen = Vector3.Distance(WorldPos(w, joints[i]), WorldPos(w, joints[i + 1]));
            Assert.Equal(boneLengths[i], actualLen, 4);
        }
        Assert.Equal(0.25f, Vector3.Distance(WorldPos(w, joints[^1]), WorldPos(w, tip)), 4);

        // Move target off-axis in 3D space.
        var offAxis = new Vector3(0.9f, 0.7f, -0.6f);
        w.Insert(targetEnt, CoreComponents.Transform.Init(("translation", Vec3(offAxis.X, offAxis.Y, offAxis.Z))));
        app.Step(1.0 / 60.0);
        Assert.True(Vector3.Distance(WorldPos(w, joints[^1]), offAxis) < 1e-3f);
        for (var i = 0; i < boneLengths.Length; i++)
        {
            var actualLen = Vector3.Distance(WorldPos(w, joints[i]), WorldPos(w, joints[i + 1]));
            Assert.Equal(boneLengths[i], actualLen, 4);
        }

        // Unreachable target: extends cleanly along direction preserving every bone length.
        var far = new Vector3(4f, 3f, 0f);
        w.Insert(targetEnt, CoreComponents.Transform.Init(("translation", Vec3(far.X, far.Y, far.Z))));
        app.Step(1.0 / 60.0);
        var totalLen = boneLengths.Sum();
        var expectedEnd = Vector3.Normalize(far) * totalLen;
        Assert.True(Vector3.Distance(WorldPos(w, joints[^1]), expectedEnd) < 1e-3f);
        _ = ik;
    }

    [Fact]
    public async Task IkSystemsSkipInEditModeAndAreDeterministicAcrossExecutors()
    {
        await using var editApp = CreateApp(AppMode.Edit);
        await editApp.StartAsync();
        var er = editApp.World.Spawn(CoreComponents.Transform.Init());
        var em = editApp.World.Spawn(CoreComponents.ChildOf.Init(("parent", er)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
        var ee = editApp.World.Spawn(CoreComponents.ChildOf.Init(("parent", em)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
        editApp.World.Spawn(AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", er), ("midJoint", em), ("endJoint", ee), ("targetPos", Vec3(1f, 0.5f, 0f))));
        editApp.World.Spawn(AnimationComponents.FabrikIk.Init(
            ("endJoint", ee), ("chainLength", 2u), ("targetPos", Vec3(-1f, 0.5f, 0f))));
        editApp.Step(1.0 / 60.0);
        Assert.True(Vector3.Distance(WorldPos(editApp.World, ee), new Vector3(0f, 2f, 0f)) < 1e-4f);

        async Task<string> RunDeterminism(ExecutorMode mode, int workers)
        {
            var host = new MultithreadedHost(coreBudget: Math.Max(4, workers));
            await using var app = App.Create(new AppOptions(
                Plugins: [TransformPlugin.Instance, AnimationPlugin.Instance, VrmPlugin.Instance],
                Mode: AppMode.Play,
                Host: host,
                ExecutorMode: mode,
                Workers: workers,
                Ambiguity: AmbiguityPolicy.Error));
            await app.StartAsync();
            var w = app.World;

            var spine = w.Spawn(CoreComponents.Transform.Init());
            var chest = w.Spawn(CoreComponents.ChildOf.Init(("parent", spine)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
            var shoulder = w.Spawn(CoreComponents.ChildOf.Init(("parent", chest)), CoreComponents.Transform.Init(("translation", Vec3(0.3f, 0.5f, 0f))));
            var elbow = w.Spawn(CoreComponents.ChildOf.Init(("parent", shoulder)), CoreComponents.Transform.Init(("translation", Vec3(0.5f, 0f, 0f))));
            var hand = w.Spawn(CoreComponents.ChildOf.Init(("parent", elbow)), CoreComponents.Transform.Init(("translation", Vec3(0.5f, 0f, 0f))));

            // Spawn child chain before parent chain to verify hierarchy-depth sorting determinism.
            w.Spawn(AnimationComponents.TwoBoneIk.Init(
                ("rootJoint", shoulder), ("midJoint", elbow), ("endJoint", hand), ("targetPos", Vec3(0.7f, 1.3f, 0.4f))));
            w.Spawn(AnimationComponents.FabrikIk.Init(
                ("endJoint", shoulder), ("chainLength", 2u), ("targetPos", Vec3(0.2f, 1.4f, 0.2f))));

            for (var i = 0; i < 4; i++) app.Step(1.0 / 60.0);
            return WorldHasher.Compute(w).Hash;
        }

        var hSingle = await RunDeterminism(ExecutorMode.Single, 1);
        var hSingle2 = await RunDeterminism(ExecutorMode.Single, 1);
        var hParallel = await RunDeterminism(ExecutorMode.Parallel, 4);
        Assert.Equal(hSingle, hSingle2);
        Assert.Equal(hSingle, hParallel);
    }

    [Fact]
    public async Task TwoBoneAndFabrikIkSkipOrFallbackCleanlyOnNonFiniteTargetPoleAndWeight()
    {
        static void AssertFiniteTransform(World w, Entity e)
        {
            var tr = w.Get(e, CoreComponents.Transform)!;
            foreach (var v in (float[])tr["translation"]!) Assert.True(float.IsFinite(v), $"Non-finite translation {v}");
            foreach (var v in (float[])tr["rotation"]!) Assert.True(float.IsFinite(v), $"Non-finite rotation {v}");
            foreach (var v in (float[])tr["scale"]!) Assert.True(float.IsFinite(v), $"Non-finite scale {v}");
        }

        await using var app = CreateApp();
        await app.StartAsync();
        var w = app.World;

        // Chain 1: TwoBoneIk with NaN / Infinity targetPos and weight -> must skip without polluting transforms.
        var r1 = w.Spawn(CoreComponents.Transform.Init());
        var m1 = w.Spawn(CoreComponents.ChildOf.Init(("parent", r1)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
        var e1 = w.Spawn(CoreComponents.ChildOf.Init(("parent", m1)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
        var ik1 = w.Spawn(AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", r1), ("midJoint", m1), ("endJoint", e1),
            ("targetPos", Vec3(float.NaN, 1f, 0f)),
            ("weight", 1f)));

        // Chain 2: TwoBoneIk with valid targetPos and Infinity polePos -> must fall back cleanly & solve without NaN.
        var r2 = w.Spawn(CoreComponents.Transform.Init());
        var m2 = w.Spawn(CoreComponents.ChildOf.Init(("parent", r2)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
        var e2 = w.Spawn(CoreComponents.ChildOf.Init(("parent", m2)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
        w.Spawn(AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", r2), ("midJoint", m2), ("endJoint", e2),
            ("targetPos", Vec3(1f, 1f, 0f)),
            ("polePos", Vec3(float.PositiveInfinity, 0f, 0f)),
            ("weight", 1f)));

        // Chain 3: TwoBoneIk with NaN weight -> must skip cleanly.
        var r3 = w.Spawn(CoreComponents.Transform.Init());
        var m3 = w.Spawn(CoreComponents.ChildOf.Init(("parent", r3)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
        var e3 = w.Spawn(CoreComponents.ChildOf.Init(("parent", m3)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
        w.Spawn(AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", r3), ("midJoint", m3), ("endJoint", e3),
            ("targetPos", Vec3(1f, 1f, 0f)),
            ("weight", float.NaN)));

        // Chain 4: FabrikIk with Infinity targetPos and NaN weight/tolerance -> must skip without polluting transforms.
        var fRoot = w.Spawn(CoreComponents.Transform.Init());
        var fMid = w.Spawn(CoreComponents.ChildOf.Init(("parent", fRoot)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
        var fEnd = w.Spawn(CoreComponents.ChildOf.Init(("parent", fMid)), CoreComponents.Transform.Init(("translation", Vec3(0f, 1f, 0f))));
        var fIk = w.Spawn(AnimationComponents.FabrikIk.Init(
            ("endJoint", fEnd), ("chainLength", 2u),
            ("targetPos", Vec3(float.PositiveInfinity, 1f, 0f)),
            ("weight", 1f)));

        app.Step(1.0 / 60.0);

        foreach (var e in new[] { r1, m1, e1, r2, m2, e2, r3, m3, e3, fRoot, fMid, fEnd })
            AssertFiniteTransform(w, e);

        // Chain 2 (non-finite polePos, valid target) should have converged to target (1, 1, 0).
        Assert.True(Vector3.Distance(WorldPos(w, e2), new Vector3(1f, 1f, 0f)) < 1e-3f);

        // Chain 1 & Chain 4 with Infinity/NaN inputs must remain at untouched (0, 2, 0).
        Assert.True(Vector3.Distance(WorldPos(w, e1), new Vector3(0f, 2f, 0f)) < 1e-4f);
        Assert.True(Vector3.Distance(WorldPos(w, e3), new Vector3(0f, 2f, 0f)) < 1e-4f);
        Assert.True(Vector3.Distance(WorldPos(w, fEnd), new Vector3(0f, 2f, 0f)) < 1e-4f);

        // Also verify Infinity targetPos on TwoBoneIk and NaN weight on FabrikIk stay clean.
        w.Insert(ik1, AnimationComponents.TwoBoneIk.Init(
            ("rootJoint", r1), ("midJoint", m1), ("endJoint", e1),
            ("targetPos", Vec3(float.PositiveInfinity, 0f, 0f)),
            ("weight", float.PositiveInfinity)));
        w.Insert(fIk, AnimationComponents.FabrikIk.Init(
            ("endJoint", fEnd), ("chainLength", 2u),
            ("targetPos", Vec3(1f, 1f, 0f)),
            ("weight", float.NaN)));
        app.Step(1.0 / 60.0);

        foreach (var e in new[] { r1, m1, e1, fRoot, fMid, fEnd })
            AssertFiniteTransform(w, e);
    }

    [Theory]
    [InlineData(1f, -1f, 1f)]
    [InlineData(1f, 1f, -1f)]
    [InlineData(-1f, -1f, -1f)]
    public async Task IkPreservesNegativeLocalScaleSignsWithoutFlippingUnderZeroDeltaAndRealReach(
        float sx, float sy, float sz)
    {
        static Quaternion ReadLocalRot(World w, Entity e)
        {
            var r = (float[])w.Get(e, CoreComponents.Transform)!["rotation"]!;
            return new Quaternion(r[0], r[1], r[2], r[3]);
        }

        // (a) Zero delta: chain is already bent in +Z plane with end at target -> 0° local rotation change!
        {
            await using var app = CreateApp();
            await app.StartAsync();
            var w = app.World;

            var rig = w.Spawn(CoreComponents.Transform.Init(
                ("translation", Vec3(0.5f, 1.0f, -0.2f)),
                ("rotation", AxisAngle(Vector3.UnitY, 0.35f))));
            var root = w.Spawn(
                CoreComponents.ChildOf.Init(("parent", rig)),
                CoreComponents.Transform.Init(
                    ("rotation", AxisAngle(Vector3.UnitX, 0.25f)),
                    ("scale", Vec3(sx, sy, sz))));
            var mid = w.Spawn(
                CoreComponents.ChildOf.Init(("parent", root)),
                CoreComponents.Transform.Init(
                    ("translation", Vec3(0f, 1.0f, 0.3f)),
                    ("scale", Vec3(sx, sy, sz))));
            var end = w.Spawn(
                CoreComponents.ChildOf.Init(("parent", mid)),
                CoreComponents.Transform.Init(
                    ("translation", Vec3(0f, 0.8f, -0.3f))));

            // Step once before spawning IK so GlobalTransforms reflect initial pose.
            app.Step(1.0 / 60.0);
            var origRootRot = ReadLocalRot(w, root);
            var origMidRot = ReadLocalRot(w, mid);
            var origMidPos = WorldPos(w, mid);
            var origEndPos = WorldPos(w, end);

            // Pole through origMidPos, target at origEndPos => worldDeltaQ == Identity!
            w.Spawn(AnimationComponents.TwoBoneIk.Init(
                ("rootJoint", root),
                ("midJoint", mid),
                ("endJoint", end),
                ("targetPos", Vec3(origEndPos.X, origEndPos.Y, origEndPos.Z)),
                ("polePos", Vec3(origMidPos.X, origMidPos.Y, origMidPos.Z)),
                ("weight", 1f),
                ("enabled", true)));

            app.Step(1.0 / 60.0);

            var afterRootRot = ReadLocalRot(w, root);
            var afterMidRot = ReadLocalRot(w, mid);
            Assert.True(MathF.Abs(Quaternion.Dot(origRootRot, afterRootRot)) > 0.9999f,
                $"Root local rotation flipped under scale ({sx},{sy},{sz}): {origRootRot} -> {afterRootRot}");
            Assert.True(MathF.Abs(Quaternion.Dot(origMidRot, afterMidRot)) > 0.9999f,
                $"Mid local rotation flipped under scale ({sx},{sy},{sz}): {origMidRot} -> {afterMidRot}");
            Assert.True(Vector3.Distance(WorldPos(w, end), origEndPos) < 1e-3f);
            Assert.True(Vector3.Distance(WorldPos(w, mid), origMidPos) < 1e-3f);
        }

        // (b) Real TwoBoneIk target reach under negative local scale!
        {
            await using var app = CreateApp();
            await app.StartAsync();
            var w = app.World;

            var rig = w.Spawn(CoreComponents.Transform.Init(
                ("translation", Vec3(1f, 0.5f, 0f)),
                ("rotation", AxisAngle(Vector3.UnitY, 0.3f))));
            var root = w.Spawn(
                CoreComponents.ChildOf.Init(("parent", rig)),
                CoreComponents.Transform.Init(("scale", Vec3(sx, sy, sz))));
            var mid = w.Spawn(
                CoreComponents.ChildOf.Init(("parent", root)),
                CoreComponents.Transform.Init(("translation", Vec3(0f, 1.0f, 0f)), ("scale", Vec3(sx, sy, sz))));
            var end = w.Spawn(
                CoreComponents.ChildOf.Init(("parent", mid)),
                CoreComponents.Transform.Init(("translation", Vec3(0f, 0.8f, 0f))));

            var target = new Vector3(1.6f, 1.2f, 0.5f);
            w.Spawn(AnimationComponents.TwoBoneIk.Init(
                ("rootJoint", root),
                ("midJoint", mid),
                ("endJoint", end),
                ("targetPos", Vec3(target.X, target.Y, target.Z)),
                ("polePos", Vec3(1f, 1.0f, 3.0f)),
                ("weight", 1f),
                ("enabled", true)));

            app.Step(1.0 / 60.0);

            var pEnd = WorldPos(w, end);
            Assert.True(Vector3.Distance(pEnd, target) < 1e-3f,
                $"TwoBoneIk missed under scale ({sx},{sy},{sz}): end={pEnd}, target={target}");
        }

        // (c) Real FabrikIk target reach under negative local scale!
        {
            await using var app = CreateApp();
            await app.StartAsync();
            var w = app.World;

            var j0 = w.Spawn(CoreComponents.Transform.Init(("scale", Vec3(sx, sy, sz))));
            var j1 = w.Spawn(
                CoreComponents.ChildOf.Init(("parent", j0)),
                CoreComponents.Transform.Init(("translation", Vec3(0f, 0.7f, 0f)), ("scale", Vec3(sx, sy, sz))));
            var j2 = w.Spawn(
                CoreComponents.ChildOf.Init(("parent", j1)),
                CoreComponents.Transform.Init(("translation", Vec3(0f, 0.7f, 0f)), ("scale", Vec3(sx, sy, sz))));
            var j3 = w.Spawn(
                CoreComponents.ChildOf.Init(("parent", j2)),
                CoreComponents.Transform.Init(("translation", Vec3(0f, 0.7f, 0f))));

            var target = new Vector3(0.9f, 1.1f, 0.4f);
            w.Spawn(AnimationComponents.FabrikIk.Init(
                ("endJoint", j3),
                ("chainLength", 3u),
                ("targetPos", Vec3(target.X, target.Y, target.Z)),
                ("iterations", 16u),
                ("tolerance", 1e-4f),
                ("weight", 1f),
                ("enabled", true)));

            app.Step(1.0 / 60.0);

            var pEnd = WorldPos(w, j3);
            Assert.True(Vector3.Distance(pEnd, target) < 1e-2f,
                $"FabrikIk missed under scale ({sx},{sy},{sz}): end={pEnd}, target={target}");
        }
    }
}
