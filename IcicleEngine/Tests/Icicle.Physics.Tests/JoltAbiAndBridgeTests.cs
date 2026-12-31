using System.Numerics;
using System.Runtime.InteropServices;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

public sealed class JoltAbiAndBridgeTests
{
    private static int Off<T>(string field) where T : struct =>
        (int)Marshal.OffsetOf<T>(field);

    [Fact]
    public void AbiStructs_MatchIcicleJoltHeaderSizesAndOffsets()
    {
        Assert.Equal(40, Marshal.SizeOf<IjDynamicProps>());
        Assert.Equal(0, Off<IjDynamicProps>(nameof(IjDynamicProps.GravityScale)));
        Assert.Equal(4, Off<IjDynamicProps>(nameof(IjDynamicProps.LinearDamping)));
        Assert.Equal(8, Off<IjDynamicProps>(nameof(IjDynamicProps.AngularDamping)));
        Assert.Equal(12, Off<IjDynamicProps>(nameof(IjDynamicProps.OverrideGravity)));
        Assert.Equal(16, Off<IjDynamicProps>(nameof(IjDynamicProps.CustomGravityX)));
        Assert.Equal(28, Off<IjDynamicProps>(nameof(IjDynamicProps.ExtraAccelX)));

        Assert.Equal(168, Marshal.SizeOf<IjBodyDesc>());
        Assert.Equal(0, Off<IjBodyDesc>(nameof(IjBodyDesc.EntityRaw)));
        Assert.Equal(8, Off<IjBodyDesc>(nameof(IjBodyDesc.Kind)));
        Assert.Equal(12, Off<IjBodyDesc>(nameof(IjBodyDesc.IsPlanar)));
        Assert.Equal(16, Off<IjBodyDesc>(nameof(IjBodyDesc.BodyFlags)));
        Assert.Equal(20, Off<IjBodyDesc>(nameof(IjBodyDesc.ColliderFlags)));
        Assert.Equal(24, Off<IjBodyDesc>(nameof(IjBodyDesc.LayerMembership)));
        Assert.Equal(28, Off<IjBodyDesc>(nameof(IjBodyDesc.LayerFilter)));
        Assert.Equal(32, Off<IjBodyDesc>(nameof(IjBodyDesc.ShapeKind)));
        Assert.Equal(36, Off<IjBodyDesc>(nameof(IjBodyDesc.Mass)));
        Assert.Equal(40, Off<IjBodyDesc>(nameof(IjBodyDesc.Friction)));
        Assert.Equal(44, Off<IjBodyDesc>(nameof(IjBodyDesc.Restitution)));
        Assert.Equal(48, Off<IjBodyDesc>(nameof(IjBodyDesc.Density)));
        Assert.Equal(52, Off<IjBodyDesc>(nameof(IjBodyDesc.PositionX)));
        Assert.Equal(64, Off<IjBodyDesc>(nameof(IjBodyDesc.RotationX)));
        Assert.Equal(80, Off<IjBodyDesc>(nameof(IjBodyDesc.LinearVelocityX)));
        Assert.Equal(92, Off<IjBodyDesc>(nameof(IjBodyDesc.AngularVelocityX)));
        Assert.Equal(104, Off<IjBodyDesc>(nameof(IjBodyDesc.HalfExtentsX)));
        Assert.Equal(116, Off<IjBodyDesc>(nameof(IjBodyDesc.Radius)));
        Assert.Equal(120, Off<IjBodyDesc>(nameof(IjBodyDesc.HalfHeight)));
        Assert.Equal(124, Off<IjBodyDesc>(nameof(IjBodyDesc.Pad0)));
        Assert.Equal(128, Off<IjBodyDesc>(nameof(IjBodyDesc.Dynamic)));

        Assert.Equal(80, Marshal.SizeOf<IjBodyState>());
        Assert.Equal(0, Off<IjBodyState>(nameof(IjBodyState.EntityRaw)));
        Assert.Equal(8, Off<IjBodyState>(nameof(IjBodyState.Handle)));
        Assert.Equal(12, Off<IjBodyState>(nameof(IjBodyState.IsPlanar)));
        Assert.Equal(16, Off<IjBodyState>(nameof(IjBodyState.Kind)));
        Assert.Equal(20, Off<IjBodyState>(nameof(IjBodyState.Sleeping)));
        Assert.Equal(24, Off<IjBodyState>(nameof(IjBodyState.Mass)));
        Assert.Equal(28, Off<IjBodyState>(nameof(IjBodyState.PositionX)));
        Assert.Equal(40, Off<IjBodyState>(nameof(IjBodyState.RotationX)));
        Assert.Equal(56, Off<IjBodyState>(nameof(IjBodyState.LinearVelocityX)));
        Assert.Equal(68, Off<IjBodyState>(nameof(IjBodyState.AngularVelocityX)));

        Assert.Equal(128, Marshal.SizeOf<IjJointDesc>());
        Assert.Equal(0, Off<IjJointDesc>(nameof(IjJointDesc.Kind)));
        Assert.Equal(4, Off<IjJointDesc>(nameof(IjJointDesc.Flags)));
        Assert.Equal(8, Off<IjJointDesc>(nameof(IjJointDesc.BodyAHandle)));
        Assert.Equal(12, Off<IjJointDesc>(nameof(IjJointDesc.BodyBHandle)));
        Assert.Equal(16, Off<IjJointDesc>(nameof(IjJointDesc.AnchorAX)));
        Assert.Equal(28, Off<IjJointDesc>(nameof(IjJointDesc.AnchorBX)));
        Assert.Equal(40, Off<IjJointDesc>(nameof(IjJointDesc.AxisAX)));
        Assert.Equal(52, Off<IjJointDesc>(nameof(IjJointDesc.AxisBX)));
        Assert.Equal(64, Off<IjJointDesc>(nameof(IjJointDesc.MinLimit)));
        Assert.Equal(68, Off<IjJointDesc>(nameof(IjJointDesc.MaxLimit)));
        Assert.Equal(72, Off<IjJointDesc>(nameof(IjJointDesc.MotorTarget)));
        Assert.Equal(76, Off<IjJointDesc>(nameof(IjJointDesc.MotorMaxForce)));
        Assert.Equal(80, Off<IjJointDesc>(nameof(IjJointDesc.SpringFrequency)));
        Assert.Equal(84, Off<IjJointDesc>(nameof(IjJointDesc.SpringDamping)));
        Assert.Equal(88, Off<IjJointDesc>(nameof(IjJointDesc.NormalAX)));
        Assert.Equal(100, Off<IjJointDesc>(nameof(IjJointDesc.NormalBX)));
        Assert.Equal(112, Off<IjJointDesc>(nameof(IjJointDesc.SwingBend)));
        Assert.Equal(116, Off<IjJointDesc>(nameof(IjJointDesc.SwingSide)));
        Assert.Equal(120, Off<IjJointDesc>(nameof(IjJointDesc.Friction)));
        Assert.Equal(124, Off<IjJointDesc>(nameof(IjJointDesc.Pad0)));

        Assert.Equal(56, Marshal.SizeOf<IjCharacterDesc>());
        Assert.Equal(0, Off<IjCharacterDesc>(nameof(IjCharacterDesc.EntityRaw)));
        Assert.Equal(8, Off<IjCharacterDesc>(nameof(IjCharacterDesc.IsPlanar)));
        Assert.Equal(12, Off<IjCharacterDesc>(nameof(IjCharacterDesc.LayerMembership)));
        Assert.Equal(16, Off<IjCharacterDesc>(nameof(IjCharacterDesc.LayerFilter)));
        Assert.Equal(20, Off<IjCharacterDesc>(nameof(IjCharacterDesc.Radius)));
        Assert.Equal(24, Off<IjCharacterDesc>(nameof(IjCharacterDesc.HalfHeight)));
        Assert.Equal(28, Off<IjCharacterDesc>(nameof(IjCharacterDesc.MaxSlopeAngle)));
        Assert.Equal(32, Off<IjCharacterDesc>(nameof(IjCharacterDesc.StepUpHeight)));
        Assert.Equal(36, Off<IjCharacterDesc>(nameof(IjCharacterDesc.StickToFloorDistance)));
        Assert.Equal(40, Off<IjCharacterDesc>(nameof(IjCharacterDesc.Mass)));
        Assert.Equal(44, Off<IjCharacterDesc>(nameof(IjCharacterDesc.MaxStrength)));
        Assert.Equal(48, Off<IjCharacterDesc>(nameof(IjCharacterDesc.GravityScale)));
        Assert.Equal(52, Off<IjCharacterDesc>(nameof(IjCharacterDesc.Pad0)));

        Assert.Equal(56, Marshal.SizeOf<IjCharacterInput>());
        Assert.Equal(0, Off<IjCharacterInput>(nameof(IjCharacterInput.PositionX)));
        Assert.Equal(12, Off<IjCharacterInput>(nameof(IjCharacterInput.DesiredVelX)));
        Assert.Equal(24, Off<IjCharacterInput>(nameof(IjCharacterInput.Flags)));
        Assert.Equal(28, Off<IjCharacterInput>(nameof(IjCharacterInput.StepUpHeight)));
        Assert.Equal(32, Off<IjCharacterInput>(nameof(IjCharacterInput.StickToFloorDistance)));
        Assert.Equal(36, Off<IjCharacterInput>(nameof(IjCharacterInput.GravityScale)));
        Assert.Equal(40, Off<IjCharacterInput>(nameof(IjCharacterInput.ExtraAccelX)));
        Assert.Equal(52, Off<IjCharacterInput>(nameof(IjCharacterInput.Drag)));

        Assert.Equal(64, Marshal.SizeOf<IjCharacterResult>());
        Assert.Equal(0, Off<IjCharacterResult>(nameof(IjCharacterResult.EntityRaw)));
        Assert.Equal(8, Off<IjCharacterResult>(nameof(IjCharacterResult.IsPlanar)));
        Assert.Equal(12, Off<IjCharacterResult>(nameof(IjCharacterResult.GroundState)));
        Assert.Equal(16, Off<IjCharacterResult>(nameof(IjCharacterResult.PositionX)));
        Assert.Equal(28, Off<IjCharacterResult>(nameof(IjCharacterResult.VelocityX)));
        Assert.Equal(40, Off<IjCharacterResult>(nameof(IjCharacterResult.GroundNormalX)));
        Assert.Equal(52, Off<IjCharacterResult>(nameof(IjCharacterResult.GroundVelocityX)));

        Assert.Equal(64, Marshal.SizeOf<IjContactEvent>());
        Assert.Equal(0, Off<IjContactEvent>(nameof(IjContactEvent.ARaw)));
        Assert.Equal(8, Off<IjContactEvent>(nameof(IjContactEvent.BRaw)));
        Assert.Equal(16, Off<IjContactEvent>(nameof(IjContactEvent.SensorRaw)));
        Assert.Equal(24, Off<IjContactEvent>(nameof(IjContactEvent.OtherRaw)));
        Assert.Equal(32, Off<IjContactEvent>(nameof(IjContactEvent.PointX)));
        Assert.Equal(44, Off<IjContactEvent>(nameof(IjContactEvent.NormalX)));
        Assert.Equal(56, Off<IjContactEvent>(nameof(IjContactEvent.Flags)));
        Assert.Equal(60, Off<IjContactEvent>(nameof(IjContactEvent.Pad0)));

        Assert.Equal(40, Marshal.SizeOf<IjContactEndEvent>());
        Assert.Equal(0, Off<IjContactEndEvent>(nameof(IjContactEndEvent.ARaw)));
        Assert.Equal(8, Off<IjContactEndEvent>(nameof(IjContactEndEvent.BRaw)));
        Assert.Equal(16, Off<IjContactEndEvent>(nameof(IjContactEndEvent.SensorRaw)));
        Assert.Equal(24, Off<IjContactEndEvent>(nameof(IjContactEndEvent.OtherRaw)));
        Assert.Equal(32, Off<IjContactEndEvent>(nameof(IjContactEndEvent.Flags)));
        Assert.Equal(36, Off<IjContactEndEvent>(nameof(IjContactEndEvent.Pad0)));

        Assert.Equal(40, Marshal.SizeOf<IjWorldStats>());
        Assert.Equal(0, Off<IjWorldStats>(nameof(IjWorldStats.HeapBytes)));
        Assert.Equal(8, Off<IjWorldStats>(nameof(IjWorldStats.Bodies)));
        Assert.Equal(12, Off<IjWorldStats>(nameof(IjWorldStats.ActiveBodies)));
        Assert.Equal(16, Off<IjWorldStats>(nameof(IjWorldStats.Contacts)));
        Assert.Equal(20, Off<IjWorldStats>(nameof(IjWorldStats.DroppedEvents)));
        Assert.Equal(24, Off<IjWorldStats>(nameof(IjWorldStats.IsMultithread)));
        Assert.Equal(28, Off<IjWorldStats>(nameof(IjWorldStats.WorkerThreads)));
        Assert.Equal(32, Off<IjWorldStats>(nameof(IjWorldStats.Characters)));
        Assert.Equal(36, Off<IjWorldStats>(nameof(IjWorldStats.Joints)));

        Assert.Equal(44, Marshal.SizeOf<IjRayQuery>());
        Assert.Equal(0, Off<IjRayQuery>(nameof(IjRayQuery.OriginX)));
        Assert.Equal(12, Off<IjRayQuery>(nameof(IjRayQuery.DirectionX)));
        Assert.Equal(24, Off<IjRayQuery>(nameof(IjRayQuery.MaxDistance)));
        Assert.Equal(28, Off<IjRayQuery>(nameof(IjRayQuery.IsPlanar)));
        Assert.Equal(32, Off<IjRayQuery>(nameof(IjRayQuery.Mask)));
        Assert.Equal(36, Off<IjRayQuery>(nameof(IjRayQuery.NearestOnly)));
        Assert.Equal(40, Off<IjRayQuery>(nameof(IjRayQuery.ExcludeSensors)));

        Assert.Equal(80, Marshal.SizeOf<IjShapeCastQuery>());
        Assert.Equal(0, Off<IjShapeCastQuery>(nameof(IjShapeCastQuery.ShapeKind)));
        Assert.Equal(4, Off<IjShapeCastQuery>(nameof(IjShapeCastQuery.IsPlanar)));
        Assert.Equal(8, Off<IjShapeCastQuery>(nameof(IjShapeCastQuery.Mask)));
        Assert.Equal(12, Off<IjShapeCastQuery>(nameof(IjShapeCastQuery.HalfExtentsX)));
        Assert.Equal(24, Off<IjShapeCastQuery>(nameof(IjShapeCastQuery.Radius)));
        Assert.Equal(28, Off<IjShapeCastQuery>(nameof(IjShapeCastQuery.HalfHeight)));
        Assert.Equal(32, Off<IjShapeCastQuery>(nameof(IjShapeCastQuery.PositionX)));
        Assert.Equal(44, Off<IjShapeCastQuery>(nameof(IjShapeCastQuery.RotationX)));
        Assert.Equal(60, Off<IjShapeCastQuery>(nameof(IjShapeCastQuery.DirectionX)));
        Assert.Equal(72, Off<IjShapeCastQuery>(nameof(IjShapeCastQuery.MaxDistance)));
        Assert.Equal(76, Off<IjShapeCastQuery>(nameof(IjShapeCastQuery.ExcludeSensors)));

        Assert.Equal(64, Marshal.SizeOf<IjOverlapShapeQuery>());
        Assert.Equal(0, Off<IjOverlapShapeQuery>(nameof(IjOverlapShapeQuery.ShapeKind)));
        Assert.Equal(4, Off<IjOverlapShapeQuery>(nameof(IjOverlapShapeQuery.IsPlanar)));
        Assert.Equal(8, Off<IjOverlapShapeQuery>(nameof(IjOverlapShapeQuery.Mask)));
        Assert.Equal(12, Off<IjOverlapShapeQuery>(nameof(IjOverlapShapeQuery.HalfExtentsX)));
        Assert.Equal(24, Off<IjOverlapShapeQuery>(nameof(IjOverlapShapeQuery.Radius)));
        Assert.Equal(28, Off<IjOverlapShapeQuery>(nameof(IjOverlapShapeQuery.HalfHeight)));
        Assert.Equal(32, Off<IjOverlapShapeQuery>(nameof(IjOverlapShapeQuery.PositionX)));
        Assert.Equal(44, Off<IjOverlapShapeQuery>(nameof(IjOverlapShapeQuery.RotationX)));
        Assert.Equal(60, Off<IjOverlapShapeQuery>(nameof(IjOverlapShapeQuery.ExcludeSensors)));

        Assert.Equal(8u, JoltAbi.AbiVersion);

        Assert.Equal(40, Marshal.SizeOf<IjQueryHit>());
        Assert.Equal(0, Off<IjQueryHit>(nameof(IjQueryHit.EntityRaw)));
        Assert.Equal(8, Off<IjQueryHit>(nameof(IjQueryHit.Distance)));
        Assert.Equal(12, Off<IjQueryHit>(nameof(IjQueryHit.PointX)));
        Assert.Equal(24, Off<IjQueryHit>(nameof(IjQueryHit.NormalX)));
        Assert.Equal(36, Off<IjQueryHit>(nameof(IjQueryHit.Pad0)));

        Assert.Equal(24, Marshal.SizeOf<IjShapeDesc>());
        Assert.Equal(0, Off<IjShapeDesc>(nameof(IjShapeDesc.Kind)));
        Assert.Equal(4, Off<IjShapeDesc>(nameof(IjShapeDesc.HalfExtentsX)));
        Assert.Equal(16, Off<IjShapeDesc>(nameof(IjShapeDesc.Radius)));
        Assert.Equal(20, Off<IjShapeDesc>(nameof(IjShapeDesc.HalfHeight)));

        Assert.Equal(36, Marshal.SizeOf<IjRaycastRequest>());
        Assert.Equal(0, Off<IjRaycastRequest>(nameof(IjRaycastRequest.OriginX)));
        Assert.Equal(12, Off<IjRaycastRequest>(nameof(IjRaycastRequest.DirX)));
        Assert.Equal(24, Off<IjRaycastRequest>(nameof(IjRaycastRequest.MaxDistance)));
        Assert.Equal(28, Off<IjRaycastRequest>(nameof(IjRaycastRequest.LayerMask)));
        Assert.Equal(32, Off<IjRaycastRequest>(nameof(IjRaycastRequest.IncludeSensors)));
        Assert.Equal(33, Off<IjRaycastRequest>(nameof(IjRaycastRequest.IsPlanar)));
        Assert.Equal(34, Off<IjRaycastRequest>(nameof(IjRaycastRequest.Pad0)));
        Assert.Equal(35, Off<IjRaycastRequest>(nameof(IjRaycastRequest.Pad1)));

        Assert.Equal(76, Marshal.SizeOf<IjShapeCastRequest>());
        Assert.Equal(0, Off<IjShapeCastRequest>(nameof(IjShapeCastRequest.Shape)));
        Assert.Equal(24, Off<IjShapeCastRequest>(nameof(IjShapeCastRequest.PosX)));
        Assert.Equal(36, Off<IjShapeCastRequest>(nameof(IjShapeCastRequest.RotX)));
        Assert.Equal(52, Off<IjShapeCastRequest>(nameof(IjShapeCastRequest.DirX)));
        Assert.Equal(64, Off<IjShapeCastRequest>(nameof(IjShapeCastRequest.MaxDistance)));
        Assert.Equal(68, Off<IjShapeCastRequest>(nameof(IjShapeCastRequest.LayerMask)));
        Assert.Equal(72, Off<IjShapeCastRequest>(nameof(IjShapeCastRequest.IncludeSensors)));
        Assert.Equal(73, Off<IjShapeCastRequest>(nameof(IjShapeCastRequest.IsPlanar)));
        Assert.Equal(74, Off<IjShapeCastRequest>(nameof(IjShapeCastRequest.Pad0)));
        Assert.Equal(75, Off<IjShapeCastRequest>(nameof(IjShapeCastRequest.Pad1)));

        Assert.Equal(60, Marshal.SizeOf<IjOverlapShapeRequest>());
        Assert.Equal(0, Off<IjOverlapShapeRequest>(nameof(IjOverlapShapeRequest.Shape)));
        Assert.Equal(24, Off<IjOverlapShapeRequest>(nameof(IjOverlapShapeRequest.PosX)));
        Assert.Equal(36, Off<IjOverlapShapeRequest>(nameof(IjOverlapShapeRequest.RotX)));
        Assert.Equal(52, Off<IjOverlapShapeRequest>(nameof(IjOverlapShapeRequest.LayerMask)));
        Assert.Equal(56, Off<IjOverlapShapeRequest>(nameof(IjOverlapShapeRequest.IncludeSensors)));
        Assert.Equal(57, Off<IjOverlapShapeRequest>(nameof(IjOverlapShapeRequest.IsPlanar)));
        Assert.Equal(58, Off<IjOverlapShapeRequest>(nameof(IjOverlapShapeRequest.Pad0)));
        Assert.Equal(59, Off<IjOverlapShapeRequest>(nameof(IjOverlapShapeRequest.Pad1)));
    }

    [Fact]
    public void JoltPhysicsWorld_MockBridge_HandlesMotorInPlaceUpdatesDegenerateShapesQueriesAndIdempotentDispose()
    {
        var mock = new RecordingJoltBridge();
        using var world = new JoltPhysicsWorld(new PhysicsWorldOptions(MaxBodies: 8), mock);

        Assert.Equal("icicle.physics.jolt", world.BackendId);
        Assert.Equal("singlethread", world.Build);

        // Degenerate 3D convex hull and 2D polygon are rejected before creating a body.
        var badHull = new RigidBodyDesc(
            RigidBodyKind.Dynamic, false, Vector3.Zero, Quaternion.Identity,
            Vector3.Zero, Vector3.Zero, 1f, RigidBodyFlags.None,
            BodyDynamicProperties.Default, SurfaceMaterial.Default,
            QueryShape.ConvexHull([Vector3.Zero, Vector3.UnitX, Vector3.UnitY]));
        Assert.Equal(PhysicsConstants.NoBodyHandle, world.CreateBody(new Entity(1), in badHull));

        var badPoly = new RigidBodyDesc(
            RigidBodyKind.Dynamic, true, Vector3.Zero, Quaternion.Identity,
            Vector3.Zero, Vector3.Zero, 1f, RigidBodyFlags.None,
            BodyDynamicProperties.Default, SurfaceMaterial.Default,
            default, QueryShape2D.Polygon([new(0f, 0f), new(1f, 0f), new(2f, 0f)]));
        Assert.Equal(PhysicsConstants.NoBodyHandle, world.CreateBody(new Entity(2), in badPoly));
        Assert.Equal(0, mock.BodyCreateCalls);

        // Create two 2D bodies + hinge joint; verify motorTarget/motorMaxForce/motorPosition update in-place without rebuilding.
        var eA = new Entity(10);
        var eB = new Entity(11);
        var jE = new Entity(12);
        var box2d = new RigidBodyDesc(
            RigidBodyKind.Dynamic, true, Vector3.Zero, Quaternion.Identity,
            Vector3.Zero, Vector3.Zero, 1f, RigidBodyFlags.None,
            BodyDynamicProperties.Default, SurfaceMaterial.Default,
            default, QueryShape2D.Box(0.5f, 0.5f));
        var hA = world.CreateBody(eA, in box2d);
        var hB = world.CreateBody(eB, in box2d);
        Assert.True(world.HasBody(eA, out var queriedA) && queriedA == hA);
        Assert.Equal(eA, world.EntityOf(hA));

        var joint = new JointDesc(
            PhysicsJointKind.Hinge, eA, eB, Vector3.Zero, Vector3.Zero,
            Vector3.UnitZ, Vector3.UnitZ, 1f, -1f, 2f, 10f, 0f, 0f, PhysicsJointFlags.None);
        Assert.True(world.UpsertJoint(jE, in joint));
        Assert.Equal(1, world.JointBuildCount);

        Assert.True(world.UpsertJoint(jE, joint with { MotorTarget = -4f, MotorMaxForce = 25f, Flags = PhysicsJointFlags.MotorPosition }));
        Assert.Equal(1, world.JointBuildCount);
        Assert.Equal(1, mock.JointMotorUpdateCalls);
        Assert.Equal((-4f, 25f, 1u), mock.LastMotorUpdate);

        // Destroying attached 2D body removes entity-handle mapping and drops associated joint entry cleanly.
        world.DestroyBody(eA);
        Assert.False(world.HasBody(eA, out var missing));
        Assert.Equal(PhysicsConstants.NoBodyHandle, missing);
        Assert.Null(world.EntityOf(hA));
        Assert.Equal(0, mock.JointDestroyCalls); // Jolt native destroys attached joints during ij_body_destroy.
        world.RemoveJoint(jE);
        Assert.Equal(0, mock.JointDestroyCalls);

        // Invalid query boundaries short-circuit without calling the bridge.
        Assert.Null(world.Raycast(Vector3.Zero, Vector3.UnitX, 0f));
        Assert.Null(world.Raycast(Vector3.Zero, Vector3.Zero, 10f));
        Assert.Null(world.Raycast(new Vector3(float.NaN, 0f, 0f), Vector3.UnitX, 10f));
        Assert.Empty(world.RaycastAll2D(Vector2.Zero, Vector2.Zero, 5f));
        Assert.Null(world.ShapeCast2D(QueryShape2D.Polygon([new(0f, 0f), new(1f, 0f), new(2f, 0f)]), QueryPose2D.Identity, Vector2.UnitX, 5f));
        Assert.Empty(world.OverlapShape2D(QueryShape2D.Polygon([new(0f, 0f), new(1f, 0f)]), QueryPose2D.Identity));
        Assert.Empty(world.OverlapPoint(new Vector3(0f, float.PositiveInfinity, 0f)));
        Assert.Equal(0, mock.QueryCalls);

        // Dispose is idempotent.
        world.Dispose();
        world.Dispose();
        Assert.Equal(1, mock.WorldDestroyCalls);
    }

    [Fact]
    public void NativeBridge_RejectsUndersizedHullSpansAndOverflowCounts()
    {
        var bridge = NativeJoltBridge.Shared;
        var world = bridge.WorldCreate(16u, 64u, 32u, 0, 4u, 2u);
        try
        {
            var desc3d = new IjBodyDesc { IsPlanar = 0u, ShapeKind = 4u };
            var desc2d = new IjBodyDesc { IsPlanar = 1u, ShapeKind = 3u };
            var shortVerts = new float[5];
            Assert.Throws<ArgumentException>(() => bridge.BodyCreate(world, in desc3d, shortVerts, 4u));
            Assert.Throws<ArgumentException>(() => bridge.BodyCreate(world, in desc2d, shortVerts, 3u));
            Assert.Throws<ArgumentException>(() => bridge.BodyCreate(world, in desc3d, shortVerts, 0x8000_0001u));

            var cast3d = new IjShapeCastQuery { IsPlanar = 0u, ShapeKind = 4u };
            Assert.Throws<ArgumentException>(() => bridge.QueryShapeCast(world, in cast3d, shortVerts, 4u, default, out _));

            var overlap2d = new IjOverlapShapeQuery { IsPlanar = 1u, ShapeKind = 3u };
            var entities = new ulong[4];
            Assert.Throws<ArgumentException>(() => bridge.QueryOverlapShape(world, in overlap2d, shortVerts, 3u, default, entities));
        }
        finally
        {
            bridge.WorldDestroy(world);
        }
    }

    [Fact]
    public void NativeBridge_BatchQueries_ValidateSpansAndReturnDeterministicResults()
    {
        var bridge = NativeJoltBridge.Shared;
        Assert.Equal(JoltAbi.AbiVersion, bridge.Version());
        var world = bridge.WorldCreate(32u, 128u, 64u, 0, 4u, 2u);
        try
        {
            var sensor = new IjBodyDesc
            {
                EntityRaw = 10u,
                Kind = 0u,
                ColliderFlags = (uint)ColliderFlags.Sensor,
                LayerMembership = 1u,
                LayerFilter = uint.MaxValue,
                ShapeKind = 0u,
                PositionX = 3f,
                RotationW = 1f,
                HalfExtentsX = 0.5f,
                HalfExtentsY = 1f,
                HalfExtentsZ = 1f,
            };
            var solidLayer1 = sensor with { EntityRaw = 20u, ColliderFlags = 0u, PositionX = 6f };
            var solidLayer2 = sensor with { EntityRaw = 30u, ColliderFlags = 0u, LayerMembership = 2u, PositionX = 9f };
            Assert.NotEqual(JoltAbi.InvalidHandle, bridge.BodyCreate(world, in sensor, default, 0u));
            Assert.NotEqual(JoltAbi.InvalidHandle, bridge.BodyCreate(world, in solidLayer1, default, 0u));
            Assert.NotEqual(JoltAbi.InvalidHandle, bridge.BodyCreate(world, in solidLayer2, default, 0u));
            bridge.WorldStep(world, 1f / 60f, 1);

            // Empty batches succeed with 0.
            Assert.Equal(0u, bridge.QueryRaycastBatch(world, default, default, default));
            Assert.Equal(0u, bridge.QueryShapeCastBatch(world, default, default, default));
            Assert.Equal(0u, bridge.QueryOverlapShapeBatch(world, default, default, default, default));

            var rayReqs = new IjRaycastRequest[]
            {
                new() { DirX = 1f, MaxDistance = 20f, LayerMask = uint.MaxValue, IncludeSensors = 1 },
                new() { DirX = 1f, MaxDistance = 20f, LayerMask = uint.MaxValue, IncludeSensors = 0 },
                new() { DirX = 1f, MaxDistance = 20f, LayerMask = 2u, IncludeSensors = 1 },
                new() { DirX = 0f, MaxDistance = 20f, LayerMask = uint.MaxValue, IncludeSensors = 1 },
            };
            var hits = new IjQueryHit[rayReqs.Length];
            var flags = new byte[rayReqs.Length];
            Assert.Throws<ArgumentException>(() => bridge.QueryRaycastBatch(world, rayReqs, hits.AsSpan(0, 2), flags));
            Assert.Throws<ArgumentException>(() => bridge.QueryRaycastBatch(world, rayReqs, hits, flags.AsSpan(0, 2)));

            Assert.Equal(3u, bridge.QueryRaycastBatch(world, rayReqs, hits, flags));
            Assert.Equal(new byte[] { 1, 1, 1, 0 }, flags);
            Assert.Equal(10u, hits[0].EntityRaw);
            Assert.Equal(20u, hits[1].EntityRaw);
            Assert.Equal(30u, hits[2].EntityRaw);

            var scReqs = new IjShapeCastRequest[]
            {
                new() { Shape = new IjShapeDesc { Kind = 1u, Radius = 0.5f }, RotW = 1f, DirX = 1f, MaxDistance = 20f, LayerMask = uint.MaxValue, IncludeSensors = 1 },
                new() { Shape = new IjShapeDesc { Kind = 1u, Radius = 0.5f }, RotW = 1f, DirX = 1f, MaxDistance = 20f, LayerMask = uint.MaxValue, IncludeSensors = 0 },
                new() { Shape = new IjShapeDesc { Kind = 1u, Radius = 0.5f }, RotW = 1f, DirX = 1f, MaxDistance = 20f, LayerMask = 2u, IncludeSensors = 1 },
                new() { Shape = new IjShapeDesc { Kind = 1u, Radius = 0.5f }, RotW = 1f, DirX = -1f, MaxDistance = 20f, LayerMask = uint.MaxValue, IncludeSensors = 1 },
            };
            Assert.Throws<ArgumentException>(() => bridge.QueryShapeCastBatch(world, scReqs, hits.AsSpan(0, 1), flags));
            Assert.Equal(3u, bridge.QueryShapeCastBatch(world, scReqs, hits, flags));
            Assert.Equal(new byte[] { 1, 1, 1, 0 }, flags);
            Assert.Equal(10u, hits[0].EntityRaw);
            Assert.Equal(20u, hits[1].EntityRaw);
            Assert.Equal(30u, hits[2].EntityRaw);

            var ovReqs = new IjOverlapShapeRequest[]
            {
                new() { Shape = new IjShapeDesc { Kind = 0u, HalfExtentsX = 12f, HalfExtentsY = 2f, HalfExtentsZ = 2f }, PosX = 5f, RotW = 1f, LayerMask = uint.MaxValue, IncludeSensors = 1 },
                new() { Shape = new IjShapeDesc { Kind = 0u, HalfExtentsX = 12f, HalfExtentsY = 2f, HalfExtentsZ = 2f }, PosX = 5f, RotW = 1f, LayerMask = uint.MaxValue, IncludeSensors = 0 },
                new() { Shape = new IjShapeDesc { Kind = 0u, HalfExtentsX = 12f, HalfExtentsY = 2f, HalfExtentsZ = 2f }, PosX = 5f, RotW = 1f, LayerMask = 2u, IncludeSensors = 1 },
            };
            var offsets = new uint[ovReqs.Length];
            var counts = new uint[ovReqs.Length];
            var entities = new ulong[8];

            Assert.Throws<ArgumentException>(() => bridge.QueryOverlapShapeBatch(world, ovReqs, entities, offsets.AsSpan(0, 1), counts));
            Assert.Throws<ArgumentException>(() => bridge.QueryOverlapShapeBatch(world, ovReqs, entities, offsets, counts.AsSpan(0, 1)));

            // Count-only fast path (entity_cap == 0) returns exact total, offsets, and counts.
            Assert.Equal(6u, bridge.QueryOverlapShapeBatch(world, ovReqs, default, offsets, counts));
            Assert.Equal(new uint[] { 0u, 3u, 5u }, offsets);
            Assert.Equal(new uint[] { 3u, 2u, 1u }, counts);

            // Truncated buffer returns full total and writes first entity_cap elements in CSR order.
            var small = new ulong[4];
            Assert.Equal(6u, bridge.QueryOverlapShapeBatch(world, ovReqs, small, offsets, counts));
            Assert.Equal(new ulong[] { 10u, 20u, 30u, 20u }, small);

            // Full CSR output.
            Assert.Equal(6u, bridge.QueryOverlapShapeBatch(world, ovReqs, entities, offsets, counts));
            Assert.Equal(new ulong[] { 10u, 20u, 30u, 20u, 30u, 30u }, entities.AsSpan(0, 6).ToArray());
        }
        finally
        {
            bridge.WorldDestroy(world);
        }
    }

    [Fact]
    public void JoltPhysicsWorld_RejectsABridgeWithAnotherAbiVersion_BeforeCreatingAWorld()
    {
        var bridge = new RecordingJoltBridge { VersionValue = JoltAbi.AbiVersion + 1u };
        var ex = Assert.Throws<InvalidOperationException>(() => new JoltPhysicsWorld(bridge: bridge));
        Assert.Contains($"expected {JoltAbi.AbiVersion}", ex.Message, StringComparison.Ordinal);
        Assert.Equal(0, bridge.WorldCreateCalls);
    }

    internal sealed class RecordingJoltBridge : IJoltBridge
    {
        private uint _nextBody = 1u;
        private uint _nextJoint = 1u;
        public int BodyCreateCalls;
        public int JointMotorUpdateCalls;
        public int JointDestroyCalls;
        public int WorldCreateCalls;
        public int WorldDestroyCalls;
        public int QueryCalls;
        public (float Target, float MaxForce, uint PositionMode) LastMotorUpdate;
        /// <summary>What was made and pushed, in order: the kind of the call and what it was given.</summary>
        public List<(string Call, byte[] Given)> Made { get; } = [];

        private static byte[] Bytes<T>(T value) where T : unmanaged => MemoryMarshal.AsBytes(new ReadOnlySpan<T>(in value)).ToArray();

        public uint VersionValue = JoltAbi.AbiVersion;
        public uint Version() => VersionValue;
        public uint WorldCreate(uint maxBodies, uint maxBodyPairs, uint maxContactConstraints, int workerThreads, uint velocityIterations, uint positionIterations) { WorldCreateCalls++; return 1u; }
        public void WorldDestroy(uint world) => WorldDestroyCalls++;
        public void WorldSetGravity(uint world, float gx, float gy, float gz) { }
        public uint BodyCreate(uint world, in IjBodyDesc desc, ReadOnlySpan<float> hullVerts, uint hullVertCount) { BodyCreateCalls++; Made.Add(("body", Bytes(desc))); return _nextBody++; }
        public void BodyDestroy(uint world, uint bodyHandle) { }
        public void BodySetPose(uint world, uint bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, uint activate) { }
        public void BodySetVelocity(uint world, uint bodyHandle, float lx, float ly, float lz, float ax, float ay, float az, uint activate) => Made.Add(("velocity", [.. Bytes(bodyHandle), .. Bytes(new Vector3(lx, ly, lz)), .. Bytes(new Vector3(ax, ay, az))]));
        public void BodyMoveKinematic(uint world, uint bodyHandle, float px, float py, float pz, float qx, float qy, float qz, float qw, float dt) { }
        public void BodyAddForce(uint world, uint bodyHandle, float fx, float fy, float fz, float tx, float ty, float tz) { }
        public void BodyAddImpulse(uint world, uint bodyHandle, float lx, float ly, float lz, float ax, float ay, float az) { }
        public void BodySetDynamicProps(uint world, uint bodyHandle, in IjDynamicProps props) { }
        public bool BodyGetInfo(uint world, uint bodyHandle, out IjBodyState state) { state = default; return false; }
        public uint JointCreate(uint world, in IjJointDesc desc) { Made.Add(("joint", Bytes(desc))); return _nextJoint++; }
        public bool JointUpdateMotor(uint world, uint jointHandle, float target, float maxForce, uint positionMode) { JointMotorUpdateCalls++; LastMotorUpdate = (target, maxForce, positionMode); return true; }
        public void JointDestroy(uint world, uint jointHandle) => JointDestroyCalls++;
        public uint CharacterCreate(uint world, in IjCharacterDesc desc, float px, float py, float pz) => 1u;
        public void CharacterDestroy(uint world, uint charHandle) { }
        public void CharacterPrepare(uint world, uint charHandle, in IjCharacterInput input) { }
        public void WorldStep(uint world, float dt, int collisionSteps) { }
        public uint WorldCapture(uint world, uint image) => 1u;
        public bool WorldGoBack(uint world, uint image) => true;
        public void WorldDropImage(uint world, uint image) { }
        public uint WorldCopyActiveStates(uint world, Span<IjBodyState> destination) => 0u;
        public uint WorldCopyAllStates(uint world, Span<IjBodyState> destination) => 0u;
        public uint WorldCopyCharacterResults(uint world, Span<IjCharacterResult> destination) => 0u;
        public void WorldGetEventCounts(uint world, out uint started, out uint ended) { started = 0u; ended = 0u; }
        public void WorldDrainEvents(uint world, Span<IjContactEvent> started, Span<IjContactEndEvent> ended) { }
        public bool WorldGetStats(uint world, out IjWorldStats stats) { stats = default; return true; }
        public uint QueryRaycast(uint world, in IjRayQuery query, ReadOnlySpan<ulong> excludeEntities, Span<IjQueryHit> hits) { QueryCalls++; return 0u; }
        public bool QueryShapeCast(uint world, in IjShapeCastQuery query, ReadOnlySpan<float> hullVerts, uint hullVertCount, ReadOnlySpan<ulong> excludeEntities, out IjQueryHit hit) { QueryCalls++; hit = default; return false; }
        public uint QueryOverlapShape(uint world, in IjOverlapShapeQuery query, ReadOnlySpan<float> hullVerts, uint hullVertCount, ReadOnlySpan<ulong> excludeEntities, Span<ulong> entities) { QueryCalls++; return 0u; }
        public uint QueryOverlapPoint(uint world, float px, float py, float pz, uint isPlanar, uint mask, uint includeSensors, ReadOnlySpan<ulong> excludeEntities, Span<ulong> entities) { QueryCalls++; return 0u; }
        public uint QueryRaycastBatch(uint world, ReadOnlySpan<IjRaycastRequest> requests, Span<IjQueryHit> hits, Span<byte> hitFlags) { Interlocked.Increment(ref QueryCalls); hitFlags[..requests.Length].Clear(); return 0u; }
        public uint QueryShapeCastBatch(uint world, ReadOnlySpan<IjShapeCastRequest> requests, Span<IjQueryHit> hits, Span<byte> hitFlags) { Interlocked.Increment(ref QueryCalls); hitFlags[..requests.Length].Clear(); return 0u; }
        public uint QueryOverlapShapeBatch(uint world, ReadOnlySpan<IjOverlapShapeRequest> requests, Span<ulong> entities, Span<uint> offsets, Span<uint> counts) { Interlocked.Increment(ref QueryCalls); if (!offsets.IsEmpty) offsets[..requests.Length].Clear(); if (!counts.IsEmpty) counts[..requests.Length].Clear(); return 0u; }
    }
}
