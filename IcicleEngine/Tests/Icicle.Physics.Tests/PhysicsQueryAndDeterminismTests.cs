using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

public sealed class PhysicsQueryAndDeterminismTests
{
    private static async Task<App> StartAppAsync(uint seed = 42u, int workerThreads = 0)
    {
        var app = App.Create(new AppOptions(
            Plugins:
            [
                TransformPlugin.Instance,
                VolumePlugin.Instance,
                (JoltPhysicsPlugin.Instance, new JsonObject { ["workerThreads"] = workerThreads }),
            ],
            Configure: new Dictionary<string, JsonObject>
            {
                ["icicle.app"] = new JsonObject { ["seed"] = seed },
            },
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        return app;
    }

    private static float[] Vec3(float x, float y, float z) => [x, y, z];
    private static float[] Vec2(float x, float y) => [x, y];

    [Fact]
    public async Task RaycastAndRaycastAll_SortByDistanceThenEntity_RespectFilterAndExclude()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        var far = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(10f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 1f, 1f)), ("layers", 1u)));

        // Two co-located overlapping boxes at x = 4 to test deterministic tie-breaking by ascending Entity.Raw.
        var nearFirst = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(4f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 1f, 1f)), ("layers", 1u)));

        var nearSecond = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(4f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 1f, 1f)), ("layers", 2u)));

        // 2D box along the same ray must be invisible to 3D raycast.
        var box2d = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(2f, 0f, 0f))),
            PhysicsComponents.RigidBody2D.Init(("kind", "static")),
            PhysicsComponents.Collider2D.Init(("shape", "box"), ("halfExtents", Vec2(0.5f, 1f)), ("layers", 1u)));

        app.Step(1.0 / 60.0);
        var q = w.GetObjectResource<IPhysicsQueries>(PhysicsResources.Queries)!;

        var nearest = q.Raycast(Vector3.Zero, Vector3.UnitX, 20f);
        Assert.NotNull(nearest);
        Assert.Equal(nearFirst, nearest.Value.Entity);
        Assert.InRange(nearest.Value.Distance, 3.49f, 3.51f);
        Assert.True(nearest.Value.Normal.X < -0.95f);

        var all = q.RaycastAll(Vector3.Zero, Vector3.UnitX, 20f);
        Assert.Equal([nearFirst, nearSecond, far], all.Select(static h => h.Entity).ToArray());

        // Layer mask filters to layer 2 only.
        var layer2Only = q.Raycast(Vector3.Zero, Vector3.UnitX, 20f, new PhysicsQueryFilter(Mask: 2u));
        Assert.NotNull(layer2Only);
        Assert.Equal(nearSecond, layer2Only.Value.Entity);

        // Exclude skips nearFirst & nearSecond, hitting far.
        var excluded = q.Raycast(Vector3.Zero, Vector3.UnitX, 20f, new PhysicsQueryFilter(Exclude: [nearFirst, nearSecond]));
        Assert.NotNull(excluded);
        Assert.Equal(far, excluded.Value.Entity);

        // 2D raycast sees only box2d.
        var hit2d = q.Raycast2D(Vector2.Zero, Vector2.UnitX, 20f);
        Assert.NotNull(hit2d);
        Assert.Equal(box2d, hit2d.Value.Entity);
        Assert.InRange(hit2d.Value.Distance, 1.49f, 1.51f);
    }

    [Fact]
    public async Task ShapeCastOverlapShapeAndOverlapPoint_AreNarrowPhaseAndDeterministicallySorted()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        // Sphere of radius 1 at origin: corner (0.9, 0.9, 0) is inside AABB [-1,1]^3 but OUTSIDE sphere (dist=1.27)!
        var sphere = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 1f)));

        var box = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(5f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f))));

        var cyl = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0.5f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "cylinder"), ("radius", 0.5f), ("halfHeight", 1f)));

        app.Step(1.0 / 60.0);
        var q = w.GetObjectResource<IPhysicsQueries>(PhysicsResources.Queries)!;

        // Narrow-phase OverlapPoint: inside sphere & cylinder; (0.9,0.9,0) is only inside cyl; (-0.9,0.9,0) is in sphere AABB corner but outside both!
        var atCenter = q.OverlapPoint(new Vector3(0.25f, 0f, 0f));
        Assert.Equal([sphere, cyl], atCenter);
        Assert.Equal([cyl], q.OverlapPoint(new Vector3(0.9f, 0.9f, 0f)));
        Assert.Empty(q.OverlapPoint(new Vector3(-0.9f, 0.9f, 0f)));

        // Narrow-phase OverlapShape: small sphere at (-0.9, 0.9, 0) with r=0.1 -> dist to origin = 1.27 > 1.1 -> empty!
        Assert.Empty(q.OverlapShape(QueryShape.Sphere(0.1f), QueryPose.At(new Vector3(-0.9f, 0.9f, 0f))));

        // Large box overlaps all 3, returned in strictly ascending Entity.Raw order.
        var bigOverlap = q.OverlapShape(QueryShape.Box(10f, 2f, 2f), QueryPose.Identity);
        Assert.Equal(new[] { sphere, box, cyl }.OrderBy(static e => e.Raw).ToArray(), bigOverlap);

        // ShapeCast sphere of radius 0.5 starting at x = 10 moving -X hits box front face (x=5.5) at distance 4.0.
        var sweep = q.ShapeCast(QueryShape.Sphere(0.5f), QueryPose.At(new Vector3(10f, 0f, 0f)), -Vector3.UnitX, 10f);
        Assert.NotNull(sweep);
        Assert.Equal(box, sweep.Value.Entity);
        Assert.InRange(sweep.Value.Distance, 3.95f, 4.05f);

        // 2D overlap with polygon shape.
        var circle2d = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody2D.Init(("kind", "static")),
            PhysicsComponents.Collider2D.Init(("shape", "circle"), ("radius", 1f)));
        app.Step(1.0 / 60.0);

        var tri = QueryShape2D.Polygon([new(-0.5f, -0.5f), new(0.5f, -0.5f), new(0f, 0.5f)]);
        Assert.Equal([circle2d], q.OverlapShape2D(tri, QueryPose2D.At(0f, 0f)));
        Assert.Equal([circle2d], q.OverlapPoint2D(new Vector2(0.5f, 0.5f)));
        Assert.Empty(q.OverlapPoint2D(new Vector2(0.9f, 0.9f)));
    }

    [Fact]
    public async Task SameSeed_TwoIndependentRuns_ProduceIdenticalWorldHashAndPoses()
    {
        static async Task<(string Hash, float[] Positions)> RunSimulationAsync()
        {
            await using var app = await StartAppAsync(seed: 12345u, workerThreads: 0);
            var w = app.World;

            w.Spawn(
                CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
                PhysicsComponents.RigidBody.Init(("kind", "static")),
                PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(15f, 0.5f, 15f)), ("friction", 0.55f)));

            var boxes = new List<Entity>();
            for (var layer = 0; layer < 4; layer++)
            {
                for (var i = 0; i < 4 - layer; i++)
                {
                    var x = (i - (3 - layer) * 0.5f) * 0.52f;
                    var y = 0.25f + layer * 0.505f;
                    boxes.Add(w.Spawn(
                        CoreComponents.Transform.Init(("translation", Vec3(x, y, 0f))),
                        PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
                        PhysicsComponents.Collider.Init(
                            ("shape", "box"),
                            ("halfExtents", Vec3(0.25f, 0.25f, 0.25f)),
                            ("friction", 0.55f),
                            ("density", 500f))));
                }
            }

            // Launch a wrecking sphere driven by the World's seeded Rng!
            var jitter = (float)(Mulberry32.NextDouble(w) - 0.5) * 0.4f;
            var ball = w.Spawn(
                CoreComponents.Transform.Init(("translation", Vec3(jitter, 1.0f, 5f))),
                PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
                PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.4f), ("density", 2400f)),
                PhysicsComponents.Velocity.Init(("linear", Vec3(0f, 0f, -14f))));
            boxes.Add(ball);

            for (var step = 0; step < 120; step++) app.Step(1.0 / 60.0);

            var coords = new List<float>(boxes.Count * 3);
            foreach (var b in boxes)
            {
                var tr = (float[])w.Get(b, CoreComponents.Transform)!["translation"]!;
                coords.AddRange(tr);
            }
            return (WorldHasher.Compute(w).Hash, [.. coords]);
        }

        var (hashA, posA) = await RunSimulationAsync();
        var (hashB, posB) = await RunSimulationAsync();

        Assert.Equal(hashA, hashB);
        Assert.Equal(posA.Length, posB.Length);
        for (var i = 0; i < posA.Length; i++)
        {
            Assert.Equal(BitConverter.SingleToInt32Bits(posA[i]), BitConverter.SingleToInt32Bits(posB[i]));
        }
    }

    [Fact]
    public async Task ThreadDispatcher_OptionalMultithreadMode_StepsAndDisposesCleanly()
    {
        await using var app = await StartAppAsync(workerThreads: 2);
        var w = app.World;

        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(10f, 0.5f, 10f))));

        var ball = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)));

        for (var i = 0; i < 60; i++) app.Step(1.0 / 60.0);

        var stats = w.GetObjectResource<IPhysicsQueries>(PhysicsResources.Queries)!.GetStats();
        Assert.Equal("multithread", stats.Build);
        Assert.Equal(2, stats.WorkerThreads);
        Assert.Equal(2, stats.Bodies);
        Assert.InRange(((float[])w.Get(ball, CoreComponents.Transform)!["translation"]!)[1], 0.35f, 0.65f);
    }

    [Fact]
    public async Task OverlapShape_ListOverload_MatchesArrayClearsPreviousAndAllocatesNothing()
    {
        await using var app = await StartAppAsync();
        var w = app.World;

        var e1 = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 1f), ("layers", 1u)));
        var e2 = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(1.5f, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f)), ("layers", 2u)));
        app.Step(1.0 / 60.0);

        var q = w.GetObjectResource<IPhysicsQueries>(PhysicsResources.Queries)!;
        var box = QueryShape.Box(5f, 2f, 2f);
        var pose = QueryPose.Identity;
        var expected = q.OverlapShape(in box, in pose);
        Assert.Equal(new[] { e1, e2 }.OrderBy(static e => e.Raw).ToArray(), expected);

        var dest = new List<Entity>(8) { Entity.FromParts(999u, 1u) };
        var count = q.OverlapShape(in box, in pose, dest);
        Assert.Equal(expected.Length, count);
        Assert.Equal(expected, dest.ToArray());

        // Filter and empty/invalid queries clear stale entries.
        var filteredCount = q.OverlapShape(in box, in pose, dest, new PhysicsQueryFilter(Mask: 2u));
        Assert.Equal(1, filteredCount);
        Assert.Equal([e2], dest.ToArray());

        Assert.Equal(0, q.OverlapShape(in box, in pose, dest, new PhysicsQueryFilter(Mask: 0u)));
        Assert.Empty(dest);

        dest.Add(e1);
        var invalidPose = QueryPose.At(new Vector3(float.NaN, 0f, 0f));
        Assert.Equal(0, q.OverlapShape(in box, in invalidPose, dest));
        Assert.Empty(dest);

        Assert.Throws<ArgumentNullException>(() => q.OverlapShape(in box, in pose, (List<Entity>)null!));

        // Zero managed allocations on steady-state calls.
        _ = q.OverlapShape(in box, in pose, dest);
        var before = GC.GetAllocatedBytesForCurrentThread();
        for (var i = 0; i < 64; i++)
            _ = q.OverlapShape(in box, in pose, dest);
        var after = GC.GetAllocatedBytesForCurrentThread();
        Assert.Equal(0L, after - before);
    }

    [Fact]
    public void Queries_DeferredNearestResolutionScratchReuseAndShapeCacheEviction_StayDeterministic()
    {
        using var q = JoltPhysicsBackend.Shared.CreateWorld();

        // Register higher Entity.Raw in Jolt before lower Entity.Raw at the exact same pose.
        var low = Entity.FromParts(10u, 1u);
        var high = Entity.FromParts(20u, 1u);
        var far = Entity.FromParts(30u, 1u);
        var box2d = Entity.FromParts(40u, 1u);
        var boxDesc = new RigidBodyDesc(
            Kind: RigidBodyKind.Static,
            IsPlanar: false,
            Position: new Vector3(4f, 0f, 0f),
            Rotation: Quaternion.Identity,
            LinearVelocity: Vector3.Zero,
            AngularVelocity: Vector3.Zero,
            Mass: 0f,
            Flags: RigidBodyFlags.None,
            Dynamic: BodyDynamicProperties.Default,
            Surface: SurfaceMaterial.Default,
            Shape3D: QueryShape.Box(0.5f, 1f, 1f));
        q.CreateBody(high, in boxDesc);
        q.CreateBody(far, boxDesc with { Position = new Vector3(9f, 0f, 0f), Shape3D = QueryShape.Sphere(0.5f) });
        q.CreateBody(low, in boxDesc);
        q.CreateBody(box2d, boxDesc with
        {
            IsPlanar = true,
            Position = new Vector3(3f, 0f, 0f),
            Shape3D = default,
            Shape2D = QueryShape2D.Circle(0.75f),
        });
        q.Step(1f / 60f);

        Assert.True(low.Raw < high.Raw);

        // Raycast nearest matches RaycastAll[0] bit-for-bit when tie arrives out of Entity.Raw order.
        var all = q.RaycastAll(Vector3.Zero, Vector3.UnitX, 20f);
        var nearest = q.Raycast(Vector3.Zero, Vector3.UnitX, 20f);
        Assert.NotNull(nearest);
        Assert.Equal(low, nearest.Value.Entity);
        Assert.Equal(BitConverter.SingleToInt32Bits(all[0].Distance), BitConverter.SingleToInt32Bits(nearest.Value.Distance));
        Assert.Equal(all[0].Point, nearest.Value.Point);
        Assert.Equal(all[0].Normal, nearest.Value.Normal);

        // Ray starting inside a solid reports fraction 0 and inverted unit direction normal.
        var inside = q.Raycast(new Vector3(4f, 0f, 0f), Vector3.UnitX, 10f);
        Assert.NotNull(inside);
        Assert.Equal(low, inside.Value.Entity);
        Assert.Equal(0f, inside.Value.Distance);
        Assert.Equal(-Vector3.UnitX, inside.Value.Normal);

        // Scratch vectors do not leak entries from non-empty to empty queries.
        Assert.NotEmpty(all);
        Assert.Empty(q.RaycastAll(new Vector3(0f, 50f, 0f), Vector3.UnitX, 10f));
        Assert.Equal(3, q.RaycastAll(Vector3.Zero, Vector3.UnitX, 20f).Length);

        // ShapeCast supersedes an earlier farther hit with a closer body registered later and resolves its normal once.
        var closer = Entity.FromParts(15u, 1u);
        q.CreateBody(closer, boxDesc with { Position = new Vector3(3.5f, 0f, 0f) });
        q.Step(1f / 60f);

        var castSphere = QueryShape.Sphere(0.5f);
        var sweep = q.ShapeCast(in castSphere, QueryPose.At(Vector3.Zero), Vector3.UnitX, 15f);
        Assert.NotNull(sweep);
        Assert.Equal(closer, sweep.Value.Entity);
        Assert.InRange(sweep.Value.Distance, 2.45f, 2.55f);
        Assert.True(sweep.Value.Normal.X < -0.95f);

        // Exercise >8 distinct primitive query shapes (hit, promotion, eviction) plus NaN rejection.
        for (var i = 1; i <= 12; i++)
        {
            var r = 0.1f * i;
            var s = QueryShape.Sphere(r);
            var b = QueryShape.Box(r, r, r);
            var c = QueryShape.Capsule(r, 0.25f);
            var cy = QueryShape.Cylinder(r, 0.25f);
            Assert.NotNull(q.ShapeCast(in s, QueryPose.At(Vector3.Zero), Vector3.UnitX, 15f));
            Assert.NotNull(q.ShapeCast(in b, QueryPose.At(Vector3.Zero), Vector3.UnitX, 15f));
            Assert.NotNull(q.ShapeCast(in c, QueryPose.At(Vector3.Zero), Vector3.UnitX, 15f));
            Assert.NotNull(q.ShapeCast(in cy, QueryPose.At(Vector3.Zero), Vector3.UnitX, 15f));

            var c2 = QueryShape2D.Circle(r);
            var b2 = QueryShape2D.Box(r, r);
            var cap2 = QueryShape2D.Capsule(r, 0.2f);
            Assert.Equal([box2d], q.OverlapShape2D(in c2, QueryPose2D.At(3f, 0f)));
            Assert.Equal([box2d], q.OverlapShape2D(in b2, QueryPose2D.At(3f, 0f)));
            Assert.Equal([box2d], q.OverlapShape2D(in cap2, QueryPose2D.At(3f, 0f)));
        }
        var nanSphere = QueryShape.Sphere(float.NaN);
        Assert.Null(q.ShapeCast(in nanSphere, QueryPose.At(Vector3.Zero), Vector3.UnitX, 15f));
        Assert.Empty(q.OverlapShape(in nanSphere, QueryPose.At(new Vector3(4f, 0f, 0f))));

        // Re-verify repeated cached hit after eviction and NaN rejection.
        var sweepAgain = q.ShapeCast(in castSphere, QueryPose.At(Vector3.Zero), Vector3.UnitX, 15f);
        Assert.Equal(sweep, sweepAgain);
        Assert.Empty(q.OverlapShape(in castSphere, QueryPose.At(new Vector3(0f, 50f, 0f))));
        Assert.Equal([low, closer, high], q.OverlapShape(in castSphere, QueryPose.At(new Vector3(4f, 0f, 0f))));
    }

    [Fact]
    public void NativeBridge_ConcurrentReadOnlyQueries_AreThreadSafeAndConsistent()
    {
        var bridge = NativeJoltBridge.Shared;
        var world = bridge.WorldCreate(64u, 256u, 64u, 0, 4u, 2u);
        try
        {
            var desc = new IjBodyDesc
            {
                EntityRaw = 77u,
                Kind = 0u,
                LayerMembership = 1u,
                LayerFilter = uint.MaxValue,
                ShapeKind = 0u,
                PositionX = 5f,
                RotationW = 1f,
                HalfExtentsX = 1f,
                HalfExtentsY = 1f,
                HalfExtentsZ = 1f,
            };
            Assert.NotEqual(JoltAbi.InvalidHandle, bridge.BodyCreate(world, in desc, default, 0u));
            bridge.WorldStep(world, 1f / 60f, 1);

            Parallel.For(0, 8, _ =>
            {
                var ray = new IjRayQuery { DirectionX = 1f, MaxDistance = 20f, Mask = uint.MaxValue, NearestOnly = 1u };
                var sc = new IjShapeCastQuery { ShapeKind = 1u, Mask = uint.MaxValue, Radius = 0.5f, RotationW = 1f, DirectionX = 1f, MaxDistance = 20f };
                var ov = new IjOverlapShapeQuery { ShapeKind = 1u, Mask = uint.MaxValue, Radius = 1.5f, PositionX = 5f, RotationW = 1f };
                var hitBuf = new IjQueryHit[4];
                var entBuf = new ulong[4];

                for (var i = 0; i < 64; i++)
                {
                    Assert.Equal(1u, bridge.QueryRaycast(world, in ray, default, hitBuf));
                    Assert.Equal(77u, hitBuf[0].EntityRaw);
                    Assert.True(bridge.QueryShapeCast(world, in sc, default, 0u, default, out var scHit));
                    Assert.Equal(77u, scHit.EntityRaw);
                    Assert.Equal(1u, bridge.QueryOverlapShape(world, in ov, default, 0u, default, entBuf));
                    Assert.Equal(77u, entBuf[0]);
                }
            });
        }
        finally
        {
            bridge.WorldDestroy(world);
        }
    }
}
