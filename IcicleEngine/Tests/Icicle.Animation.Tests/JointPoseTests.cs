using System.Numerics;
using Icicle.Animation;
using Icicle.Core;

namespace Icicle.Animation.Tests;

public sealed class JointPoseTests
{
    private sealed class Rig : IDisposable
    {
        public readonly World World;
        public readonly Entity Parent;
        public readonly Entity Upper;
        public readonly Entity Lower;
        public readonly Entity Tip;
        public readonly JointPose Pose;

        public Rig()
        {
            var rb = new RegistryBuilder();
            rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.ChildOf);
            rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.GlobalTransform);
            rb.Add("icicle.app", ComponentDefinition.Kind, CoreComponents.Transform);
            World = new World(rb.Build(), new WorldOptions(ChunkRows: 16));

            Parent = World.Spawn(CoreComponents.Transform.Init(
                ("translation", new[] { 1f, 2f, -0.5f }),
                ("rotation", AxisAngle(Vector3.UnitY, 0.4f)),
                ("scale", new[] { 2f, 2f, 2f })));
            Upper = World.Spawn(
                CoreComponents.ChildOf.Init(("parent", Parent)),
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0.5f, 0f })));
            Lower = World.Spawn(
                CoreComponents.ChildOf.Init(("parent", Upper)),
                CoreComponents.Transform.Init(("translation", new[] { 0f, 1f, 0f })));
            Tip = World.Spawn(
                CoreComponents.ChildOf.Init(("parent", Lower)),
                CoreComponents.Transform.Init(("translation", new[] { 0f, 0.8f, 0f })));

            var nodes = new QuerySpec([QueryTerm.Write(CoreComponents.Transform), QueryTerm.Write(CoreComponents.GlobalTransform)]);
            TransformMath.PlaceSubtree(Parent, World.Query(nodes), World);
            World.Tick = 1;
            Pose = new JointPose(
                World.Query(nodes),
                World.Query(new QuerySpec([QueryTerm.Read(CoreComponents.GlobalTransform)])),
                World.Query(new QuerySpec([QueryTerm.Read(CoreComponents.ChildOf)])),
                World);
        }

        public float[] Global(Entity e) => (float[])World.Get(e, CoreComponents.GlobalTransform)!["matrix"]!;

        public float[] LocalRotation(Entity e) => (float[])World.Get(e, CoreComponents.Transform)!["rotation"]!;

        public void AssertConsistent(params Entity[] entities)
        {
            foreach (var e in entities)
            {
                var expected = TransformMath.CurrentGlobalMatrix(World, e);
                var actual = Global(e);
                for (var k = 0; k < 12; k++)
                    Assert.InRange(MathF.Abs(expected[k] - actual[k]), 0f, 1e-5f);
            }
        }

        public uint[] ChunkTicks(bool children) => World.Archetypes
            .Single(a => a.Has(CoreComponents.Transform) && a.Has(CoreComponents.ChildOf) == children)
            .Chunks[0].Ticks.ToArray();

        public void Dispose() => World.Dispose();
    }

    private static float[] AxisAngle(Vector3 axis, float radians)
    {
        var q = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), radians);
        return [q.X, q.Y, q.Z, q.W];
    }

    private static Quaternion Quat(Vector3 axis, float radians)
    {
        var r = AxisAngle(axis, radians);
        return new Quaternion(r[0], r[1], r[2], r[3]);
    }

    [Fact]
    public void RotateWritesOneJointAndReplacesItsSubtreeUnderItsParent()
    {
        using var rig = new Rig();
        var parentBefore = rig.Global(rig.Parent);
        var q = Quat(Vector3.UnitZ, 0.7f);

        Assert.True(rig.Pose.Rotate(rig.Lower, q));

        Assert.Equal([q.X, q.Y, q.Z, q.W], rig.LocalRotation(rig.Lower));
        rig.AssertConsistent(rig.Upper, rig.Lower, rig.Tip);
        Assert.Equal(parentBefore, rig.Global(rig.Parent));
    }

    [Fact]
    public void RotateMarksOnlyTheWrittenSubtreeChanged()
    {
        using var rig = new Rig();
        var parentTicks = rig.ChunkTicks(children: false);
        var childTicks = rig.ChunkTicks(children: true);

        Assert.True(rig.Pose.Rotate(rig.Upper, Quat(Vector3.UnitX, 0.3f)));

        Assert.NotEqual(childTicks, rig.ChunkTicks(children: true));
        Assert.Equal(parentTicks, rig.ChunkTicks(children: false));
    }

    [Fact]
    public void SetRotationBatchesWritesThatOnePlaceFromTheirRootMakesConsistent()
    {
        using var rig = new Rig();
        var tipBefore = rig.Global(rig.Tip);
        var qUpper = Quat(Vector3.UnitX, -0.5f);
        var qLower = Quat(Vector3.UnitZ, 0.9f);

        Assert.True(rig.Pose.SetRotation(rig.Upper, qUpper));
        Assert.True(rig.Pose.SetRotation(rig.Lower, qLower));
        Assert.Equal(tipBefore, rig.Global(rig.Tip));

        rig.Pose.Place(rig.Upper);

        Assert.Equal([qUpper.X, qUpper.Y, qUpper.Z, qUpper.W], rig.LocalRotation(rig.Upper));
        Assert.Equal([qLower.X, qLower.Y, qLower.Z, qLower.W], rig.LocalRotation(rig.Lower));
        rig.AssertConsistent(rig.Upper, rig.Lower, rig.Tip);
    }

    [Fact]
    public void ReadsParentAndGlobalsAndRefusesEntitiesWithoutATransform()
    {
        using var rig = new Rig();
        var loose = rig.World.Spawn();
        Span<float> m = stackalloc float[12];

        Assert.True(rig.Pose.TryGetParentGlobal(rig.Lower, m));
        Assert.Equal(rig.Global(rig.Upper), m.ToArray());
        Assert.False(rig.Pose.TryGetParentGlobal(rig.Parent, m));
        Assert.True(rig.Pose.TryGetLocal(rig.Lower, out var local));
        Assert.Equal(new Vector3(0f, 1f, 0f), local.Translation);

        Assert.False(rig.Pose.TryGetLocal(loose, out _));
        Assert.False(rig.Pose.SetRotation(loose, Quat(Vector3.UnitY, 1f)));
        Assert.False(rig.Pose.Rotate(loose, Quat(Vector3.UnitY, 1f)));
    }
}
