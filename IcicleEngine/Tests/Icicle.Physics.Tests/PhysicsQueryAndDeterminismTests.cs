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
        var q = w.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;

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
        var q = w.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;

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
            var jitter = (float)(Xoshiro256StarStar.NextDouble(w) - 0.5) * 0.4f;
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

        var stats = w.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!.GetStats();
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

        var q = w.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;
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
        Assert.Equal(0L, Allocations.Measure(() =>
        {
            for (var i = 0; i < 64; i++)
                _ = q.OverlapShape(in box, in pose, dest);
        }));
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

    [Fact]
    public void PhysicsQueriesResource_IsThreadSafeOnNativeAndConflictsWithPhysicsStepSystems()
    {
        Assert.Equal(!OperatingSystem.IsBrowser(), PhysicsResources.Queries.ThreadSafe);

        var readerA = SystemDefinition.Define(
            "test.physics.queryReaderA",
            on: CoreSchedules.FixedUpdate,
            paramsMap: new() { ["queries"] = SystemParam.Res(PhysicsResources.Queries) },
            run: static _ => { });
        var readerB = SystemDefinition.Define(
            "test.physics.queryReaderB",
            on: CoreSchedules.FixedUpdate,
            paramsMap: new() { ["queries"] = SystemParam.Res(PhysicsResources.Queries) },
            run: static _ => { });

        var accessA = SystemAccess.Of(readerA);
        var accessB = SystemAccess.Of(readerB);
        Assert.Equal(OperatingSystem.IsBrowser(), accessA.Pinned);
        Assert.False(accessA.ConflictsWith(accessB));

        foreach (var stepSys in new[] { PhysicsStep.PrepareSystem, PhysicsStep.StepSystem, PhysicsStep.WritebackSystem })
        {
            var stepAccess = SystemAccess.Of(stepSys);
            Assert.False(stepAccess.Exclusive);
            Assert.True(stepAccess.ConflictsWith(accessA), $"Expected {stepSys.Id} to conflict with Res(PhysicsResources.Queries).");
        }
    }

    [Fact]
    public async Task ParallelExecutor_ConcurrentPhysicsQuerySystems_StayDeterministicWithoutScratchCorruption()
    {
        const int readerCount = 6;
        var failures = new System.Collections.Concurrent.ConcurrentQueue<string>();
        var observedThreads = new System.Collections.Concurrent.ConcurrentDictionary<int, byte>();
        var invocations = new int[readerCount];
        var fixedEntities = new Entity[10];
        var ready = false;
        var systems = new SystemDefinition[readerCount];

        for (var r = 0; r < readerCount; r++)
        {
            var readerIndex = r;
            systems[r] = SystemDefinition.Define(
                $"test.physics.concurrentReader.{readerIndex}",
                on: CoreSchedules.FixedUpdate,
                after: readerIndex < readerCount - 1 ? [PhysicsPlugin.PhysicsSetId] : null,
                paramsMap: new() { ["queries"] = SystemParam.Res(PhysicsResources.Queries) },
                run: ctx =>
                {
                    if (!Volatile.Read(ref ready)) return;
                    if (!ctx.TryResource<PhysicsQueries>("queries", out var q)) return;
                    observedThreads[Environment.CurrentManagedThreadId] = 1;

                    var localList = new List<Entity>(16);
                    var excludeCount = 1 + (readerIndex % 4);
                    var excludes = new Entity[excludeCount];
                    for (var i = 0; i < excludeCount; i++)
                        excludes[i] = fixedEntities[i];

                    for (var iter = 0; iter < 16; iter++)
                    {
                        var allHits = q.RaycastAll(new Vector3(-5f, 0f, 0f), Vector3.UnitX, 40f, new PhysicsQueryFilter(Mask: 1u));
                        if (allHits.Length != fixedEntities.Length)
                        {
                            failures.Enqueue($"Reader {readerIndex} RaycastAll len={allHits.Length}, expected {fixedEntities.Length}");
                            return;
                        }
                        for (var i = 0; i < fixedEntities.Length; i++)
                        {
                            if (allHits[i].Entity != fixedEntities[i])
                            {
                                failures.Enqueue($"Reader {readerIndex} RaycastAll[{i}]={allHits[i].Entity}, expected {fixedEntities[i]}");
                                return;
                            }
                        }

                        var filteredHits = q.RaycastAll(new Vector3(-5f, 0f, 0f), Vector3.UnitX, 40f, new PhysicsQueryFilter(Mask: 1u, Exclude: excludes));
                        if (filteredHits.Length != fixedEntities.Length - excludeCount)
                        {
                            failures.Enqueue($"Reader {readerIndex} filtered RaycastAll len={filteredHits.Length}");
                            return;
                        }

                        var ovShape = QueryShape.Box(20f, 2f, 2f);
                        var ovPose = QueryPose.At(new Vector3(10f, 0f, 0f));
                        var ovArr = q.OverlapShape(in ovShape, in ovPose, new PhysicsQueryFilter(Mask: 1u, Exclude: excludes));
                        var ovCount = q.OverlapShape(in ovShape, in ovPose, localList, new PhysicsQueryFilter(Mask: 1u, Exclude: excludes));
                        if (ovArr.Length != fixedEntities.Length - excludeCount || ovCount != ovArr.Length)
                        {
                            failures.Enqueue($"Reader {readerIndex} OverlapShape mismatch arr={ovArr.Length} list={ovCount}");
                            return;
                        }
                        for (var i = 0; i < ovArr.Length; i++)
                        {
                            if (ovArr[i] != localList[i] || ovArr[i] != fixedEntities[excludeCount + i])
                            {
                                failures.Enqueue($"Reader {readerIndex} OverlapShape[{i}] corrupted");
                                return;
                            }
                        }

                        var bodies = q.GetBodies();
                        if (bodies.Length < fixedEntities.Length)
                        {
                            failures.Enqueue($"Reader {readerIndex} GetBodies len={bodies.Length}");
                            return;
                        }
                    }

                    Interlocked.Increment(ref invocations[readerIndex]);
                });
        }

        var plugin = new PluginDefinition(
            "test.physics.concurrentReaders",
            requires: [PhysicsPlugin.Instance],
            register: systems);

        await using var app = App.Create(new AppOptions(
            Plugins:
            [
                TransformPlugin.Instance,
                VolumePlugin.Instance,
                (JoltPhysicsPlugin.Instance, new JsonObject { ["workerThreads"] = 0 }),
                plugin,
            ],
            Host: new MultithreadedHost(coreBudget: 4),
            ExecutorMode: ExecutorMode.Parallel,
            Workers: 4));
        await app.StartAsync();

        var w = app.World;
        for (var i = 0; i < fixedEntities.Length; i++)
        {
            fixedEntities[i] = w.Spawn(
                CoreComponents.Transform.Init(("translation", Vec3(i * 2.5f, 0f, 0f))),
                PhysicsComponents.RigidBody.Init(("kind", "static")),
                PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.4f, 0.8f, 0.8f)), ("layers", 1u)));
        }
        // Spawn dynamic bodies on layer 2 so PhysicsStep mutates Jolt every tick while readers query layer 1.
        for (var i = 0; i < 4; i++)
        {
            w.Spawn(
                CoreComponents.Transform.Init(("translation", Vec3(i * 2f, 10f + i, 5f))),
                PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
                PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.4f), ("layers", 2u)));
        }

        // First step syncs bodies into Jolt before readers observe all static boxes.
        app.Step(1.0 / 60.0);
        Volatile.Write(ref ready, true);

        for (var step = 0; step < 20; step++)
            app.Step(1.0 / 60.0);

        Assert.Empty(failures);
        for (var r = 0; r < readerCount; r++)
            Assert.Equal(20, invocations[r]);
        if (!OperatingSystem.IsBrowser() && Environment.ProcessorCount > 1)
            Assert.True(observedThreads.Count > 1, "Expected concurrent physics query readers to fan out across worker threads.");
    }

    [Fact]
    public void BatchQueries_SmallAndLargeParallelBatches_MatchSingleQueriesBitForBit()
    {
        using var world = JoltPhysicsBackend.Shared.CreateWorld();

        var sensor = Entity.FromParts(5u, 1u);
        var tieHigh = Entity.FromParts(25u, 1u);
        var tieLow = Entity.FromParts(15u, 1u);
        var layer2 = Entity.FromParts(30u, 1u);
        var planar2d = Entity.FromParts(40u, 1u);

        var baseDesc = new RigidBodyDesc(
            Kind: RigidBodyKind.Static,
            IsPlanar: false,
            Position: Vector3.Zero,
            Rotation: Quaternion.Identity,
            LinearVelocity: Vector3.Zero,
            AngularVelocity: Vector3.Zero,
            Mass: 0f,
            Flags: RigidBodyFlags.None,
            Dynamic: BodyDynamicProperties.Default,
            Surface: SurfaceMaterial.Default,
            Shape3D: QueryShape.Box(0.5f, 1f, 1f));

        world.CreateBody(sensor, baseDesc with
        {
            Position = new Vector3(2f, 0f, 0f),
            Surface = SurfaceMaterial.Default with { Flags = ColliderFlags.Sensor },
        });
        world.CreateBody(tieHigh, baseDesc with { Position = new Vector3(5f, 0f, 0f) });
        world.CreateBody(tieLow, baseDesc with { Position = new Vector3(5f, 0f, 0f) });
        world.CreateBody(layer2, baseDesc with
        {
            Position = new Vector3(8f, 0f, 0f),
            Surface = SurfaceMaterial.Default with { Layers = new CollisionLayers(2u, PhysicsConstants.AllLayers) },
            Shape3D = QueryShape.Sphere(0.75f),
        });
        world.CreateBody(planar2d, baseDesc with
        {
            IsPlanar = true,
            Position = new Vector3(1f, 0f, 0f),
            Shape3D = default,
            Shape2D = QueryShape2D.Circle(1f),
        });

        for (var i = 0; i < 24; i++)
        {
            var e = Entity.FromParts((uint)(100 + i), 1u);
            var x = -6f + (i % 6) * 2.4f;
            var y = 1.5f + (i / 6) * 1.6f;
            var z = ((i & 1) == 0 ? -2.2f : 2.2f);
            var shape = (i % 4) switch
            {
                0 => QueryShape.Box(0.45f, 0.45f, 0.45f),
                1 => QueryShape.Sphere(0.5f),
                2 => QueryShape.Capsule(0.3f, 0.35f),
                _ => QueryShape.Cylinder(0.35f, 0.45f),
            };
            world.CreateBody(e, baseDesc with
            {
                Position = new Vector3(x, y, z),
                Surface = SurfaceMaterial.Default with { Layers = new CollisionLayers((i % 3 == 0) ? 2u : 1u, PhysicsConstants.AllLayers) },
                Shape3D = shape,
            });
        }
        world.Step(1f / 60f);

        // Empty batches and undersized output validation.
        Assert.Equal(0, world.RaycastBatch(ReadOnlySpan<RaycastRequest>.Empty, Span<QueryHit?>.Empty));
        Assert.Equal(0, world.ShapeCastBatch(ReadOnlySpan<ShapeCastRequest>.Empty, Span<QueryHit?>.Empty));
        Assert.Equal(0, world.OverlapShapeBatch(ReadOnlySpan<OverlapShapeRequest>.Empty, Span<Entity>.Empty));

        var oneRay = new[] { new RaycastRequest(Vector3.Zero, Vector3.UnitX, 20f) };
        Assert.Throws<ArgumentException>(() => world.RaycastBatch(oneRay, Span<QueryHit?>.Empty));

        var oneCast = new[] { new ShapeCastRequest(QueryShape.Sphere(0.4f), QueryPose.Identity, Vector3.UnitX, 20f) };
        Assert.Throws<ArgumentException>(() => world.ShapeCastBatch(oneCast, Span<QueryHit?>.Empty));

        var twoOverlaps = new[]
        {
            new OverlapShapeRequest(QueryShape.Sphere(1f), QueryPose.Identity),
            new OverlapShapeRequest(QueryShape.Sphere(1f), QueryPose.Identity),
        };
        Assert.Throws<ArgumentException>(() => world.OverlapShapeBatch(twoOverlaps, Span<Entity>.Empty, offsets: new int[1], counts: new int[2]));
        Assert.Throws<ArgumentException>(() => world.OverlapShapeBatch(twoOverlaps, Span<Entity>.Empty, offsets: new int[2], counts: new int[1]));

        // Sensor include/exclude + layer mask + ConvexHull fallback in small batch.
        var hull = QueryShape.ConvexHull([
            new(-0.4f, -0.4f, -0.4f), new(0.4f, -0.4f, -0.4f),
            new(0f, 0.4f, -0.4f), new(0f, 0f, 0.4f),
        ]);
        var smallRays = new RaycastRequest[]
        {
            new(Vector3.Zero, Vector3.UnitX, 20f, IncludeSensors: true),
            new(Vector3.Zero, Vector3.UnitX, 20f, IncludeSensors: false),
            new(Vector3.Zero, Vector3.UnitX, 20f, LayerMask: 2u, IncludeSensors: true),
            new(Vector3.Zero, Vector3.Zero, 20f),
            new(new Vector3(float.NaN, 0f, 0f), Vector3.UnitX, 20f),
            new(Vector3.Zero, Vector3.UnitX, -1f),
            new(Vector3.Zero, Vector3.UnitX, 20f, LayerMask: 0u),
        };
        var smallRayOut = new QueryHit?[smallRays.Length];
        Assert.Equal(3, world.RaycastBatch(smallRays, smallRayOut));
        Assert.Equal(sensor, smallRayOut[0]!.Value.Entity);
        Assert.Equal(tieLow, smallRayOut[1]!.Value.Entity);
        Assert.Equal(layer2, smallRayOut[2]!.Value.Entity);
        for (var i = 3; i < smallRays.Length; i++) Assert.Null(smallRayOut[i]);

        var smallCasts = new ShapeCastRequest[]
        {
            new(QueryShape.Sphere(0.4f), QueryPose.Identity, Vector3.UnitX, 20f, IncludeSensors: true),
            new(QueryShape.Sphere(0.4f), QueryPose.Identity, Vector3.UnitX, 20f, IncludeSensors: false),
            new(hull, QueryPose.Identity, Vector3.UnitX, 20f, LayerMask: 2u),
            new(QueryShape.Sphere(0.4f), QueryPose.Identity, -Vector3.UnitX, 20f),
        };
        var smallCastOut = new QueryHit?[smallCasts.Length];
        Assert.Equal(3, world.ShapeCastBatch(smallCasts, smallCastOut));
        Assert.Equal(sensor, smallCastOut[0]!.Value.Entity);
        Assert.Equal(tieLow, smallCastOut[1]!.Value.Entity);
        Assert.Equal(layer2, smallCastOut[2]!.Value.Entity);
        Assert.Null(smallCastOut[3]);

        var smallOverlaps = new OverlapShapeRequest[]
        {
            new(QueryShape.Box(10f, 1.5f, 1.5f), QueryPose.At(new Vector3(5f, 0f, 0f)), IncludeSensors: true),
            new(QueryShape.Box(10f, 1.5f, 1.5f), QueryPose.At(new Vector3(5f, 0f, 0f)), IncludeSensors: false),
            new(hull, QueryPose.At(new Vector3(8f, 0f, 0f)), LayerMask: 2u),
        };
        var smallOffsets = new int[smallOverlaps.Length];
        var smallCounts = new int[smallOverlaps.Length];
        var smallEnts = new Entity[16];
        var smallTotal = world.OverlapShapeBatch(smallOverlaps, smallEnts, smallOffsets, smallCounts);
        Assert.Equal(8, smallTotal); // 4 (with sensor) + 3 (without sensor) + 1 (hull on layer2)
        Assert.Equal([sensor, tieLow, tieHigh, layer2], smallEnts.AsSpan(smallOffsets[0], smallCounts[0]).ToArray());
        Assert.Equal([tieLow, tieHigh, layer2], smallEnts.AsSpan(smallOffsets[1], smallCounts[1]).ToArray());
        Assert.Equal([layer2], smallEnts.AsSpan(smallOffsets[2], smallCounts[2]).ToArray());

        // Large batches (>= 128) trigger parallel chunking on Native and must match single queries bit-for-bit.
        const int n = 160;
        var rayReqs = new RaycastRequest[n];
        var castReqs = new ShapeCastRequest[n];
        var ovReqs = new OverlapShapeRequest[n];
        for (var i = 0; i < n; i++)
        {
            var angle = i * 0.21f;
            var y = (i % 7) * 1.1f;
            var origin = new Vector3(MathF.Cos(angle) * 10f, y, MathF.Sin(angle) * 10f);
            var target = new Vector3(MathF.Sin(angle * 2f) * 3f, y * 0.6f, MathF.Cos(angle * 2f) * 3f);
            var dir = (i % 19 == 0) ? Vector3.Zero : Vector3.Normalize(target - origin);
            var mask = (i % 5) switch { 0 => 1u, 1 => 2u, 2 => 0u, _ => PhysicsConstants.AllLayers };
            rayReqs[i] = new RaycastRequest(origin, dir, 22f, LayerMask: mask, IncludeSensors: true);

            var shape = (i % 4) switch
            {
                0 => QueryShape.Sphere(0.45f),
                1 => QueryShape.Box(0.4f, 0.4f, 0.4f),
                2 => QueryShape.Capsule(0.25f, 0.3f),
                _ => QueryShape.Cylinder(0.3f, 0.35f),
            };
            var rot = Quaternion.CreateFromYawPitchRoll(angle * 0.3f, angle * 0.15f, 0f);
            castReqs[i] = new ShapeCastRequest(shape, new QueryPose(origin, rot), dir, 22f, LayerMask: mask, IncludeSensors: true);

            var ovShape = (i % 4) switch
            {
                0 => QueryShape.Sphere(1.8f),
                1 => QueryShape.Box(1.5f, 1.5f, 1.5f),
                2 => QueryShape.Capsule(1.1f, 0.9f),
                _ => QueryShape.Cylinder(1.2f, 1.0f),
            };
            var ovPos = new Vector3(-5f + (i % 10) * 1.2f, (i % 6) * 1.0f, -3f + ((i / 10) % 6) * 1.2f);
            ovReqs[i] = new OverlapShapeRequest(ovShape, new QueryPose(ovPos, rot), LayerMask: mask, IncludeSensors: true);
        }

        var rayResults = new QueryHit?[n];
        var batchRayHits = world.RaycastBatch(rayReqs, rayResults);
        var expectedRayHits = 0;
        for (var i = 0; i < n; i++)
        {
            var expected = world.Raycast(rayReqs[i].Origin, rayReqs[i].Direction, rayReqs[i].MaxDistance, new PhysicsQueryFilter(rayReqs[i].LayerMask));
            if (expected.HasValue) expectedRayHits++;
            AssertHitBitIdentical(expected, rayResults[i]);
        }
        Assert.Equal(expectedRayHits, batchRayHits);

        var castResults = new QueryHit?[n];
        var batchCastHits = world.ShapeCastBatch(castReqs, castResults);
        var expectedCastHits = 0;
        for (var i = 0; i < n; i++)
        {
            var shape = castReqs[i].Shape;
            var pose = castReqs[i].Pose;
            var expected = world.ShapeCast(in shape, in pose, castReqs[i].Direction, castReqs[i].MaxDistance, new PhysicsQueryFilter(castReqs[i].LayerMask));
            if (expected.HasValue) expectedCastHits++;
            AssertHitBitIdentical(expected, castResults[i]);
        }
        Assert.Equal(expectedCastHits, batchCastHits);

        var expectedOverlaps = new Entity[n][];
        var expectedTotal = 0;
        for (var i = 0; i < n; i++)
        {
            var shape = ovReqs[i].Shape;
            var pose = ovReqs[i].Pose;
            expectedOverlaps[i] = world.OverlapShape(in shape, in pose, new PhysicsQueryFilter(ovReqs[i].LayerMask));
            expectedTotal += expectedOverlaps[i].Length;
        }
        Assert.True(expectedTotal > 10, $"Expected > 10 overlap hits for large batch test, got {expectedTotal}.");

        // Count-only (no offsets/counts and with offsets/counts).
        Assert.Equal(expectedTotal, world.OverlapShapeBatch(ovReqs, Span<Entity>.Empty));
        var ovOffsets = new int[n];
        var ovCounts = new int[n];
        Assert.Equal(expectedTotal, world.OverlapShapeBatch(ovReqs, Span<Entity>.Empty, ovOffsets, ovCounts));

        // Full CSR output.
        var fullEnts = new Entity[expectedTotal + 8];
        Assert.Equal(expectedTotal, world.OverlapShapeBatch(ovReqs, fullEnts, ovOffsets, ovCounts));
        var running = 0;
        for (var i = 0; i < n; i++)
        {
            Assert.Equal(running, ovOffsets[i]);
            Assert.Equal(expectedOverlaps[i].Length, ovCounts[i]);
            Assert.Equal(expectedOverlaps[i], fullEnts.AsSpan(ovOffsets[i], ovCounts[i]).ToArray());
            running += expectedOverlaps[i].Length;
        }

        // Truncated entity_cap on large parallel batch matches first cap elements of full CSR output.
        var truncCap = expectedTotal / 2;
        var truncEnts = new Entity[truncCap];
        var truncOffsets = new int[n];
        var truncCounts = new int[n];
        Assert.Equal(expectedTotal, world.OverlapShapeBatch(ovReqs, truncEnts, truncOffsets, truncCounts));
        Assert.Equal(ovOffsets, truncOffsets);
        Assert.Equal(ovCounts, truncCounts);
        Assert.Equal(fullEnts.AsSpan(0, truncCap).ToArray(), truncEnts);

        static void AssertHitBitIdentical(QueryHit? expected, QueryHit? actual)
        {
            Assert.Equal(expected.HasValue, actual.HasValue);
            if (!expected.HasValue) return;
            var e = expected.Value;
            var a = actual!.Value;
            Assert.Equal(e.Entity, a.Entity);
            Assert.Equal(BitConverter.SingleToInt32Bits(e.Distance), BitConverter.SingleToInt32Bits(a.Distance));
            Assert.Equal(BitConverter.SingleToInt32Bits(e.Point.X), BitConverter.SingleToInt32Bits(a.Point.X));
            Assert.Equal(BitConverter.SingleToInt32Bits(e.Point.Y), BitConverter.SingleToInt32Bits(a.Point.Y));
            Assert.Equal(BitConverter.SingleToInt32Bits(e.Point.Z), BitConverter.SingleToInt32Bits(a.Point.Z));
            Assert.Equal(BitConverter.SingleToInt32Bits(e.Normal.X), BitConverter.SingleToInt32Bits(a.Normal.X));
            Assert.Equal(BitConverter.SingleToInt32Bits(e.Normal.Y), BitConverter.SingleToInt32Bits(a.Normal.Y));
            Assert.Equal(BitConverter.SingleToInt32Bits(e.Normal.Z), BitConverter.SingleToInt32Bits(a.Normal.Z));
        }
    }

    [Fact]
    public void PhysicsQueries_DefaultBatchImplementations_FallbackToSingleQueries()
    {
        PhysicsQueries queries = new StubPhysicsQueries();

        var rayReqs = new[]
        {
            new RaycastRequest(Vector3.Zero, Vector3.UnitX, 10f, LayerMask: 1u, IncludeSensors: true),
            new RaycastRequest(Vector3.Zero, Vector3.UnitX, 10f, LayerMask: 1u, IncludeSensors: false),
            new RaycastRequest(Vector3.Zero, Vector3.UnitX, 10f, LayerMask: 0u),
        };
        var rayOut = new QueryHit?[3];
        Assert.Equal(2, queries.RaycastBatch(rayReqs, rayOut));
        Assert.Equal(new Entity(11u), rayOut[0]!.Value.Entity);
        Assert.Equal(new Entity(111u), rayOut[1]!.Value.Entity);
        Assert.Null(rayOut[2]);

        var castReqs = new[]
        {
            new ShapeCastRequest(QueryShape.Sphere(0.5f), QueryPose.Identity, Vector3.UnitX, 10f, LayerMask: 1u, IncludeSensors: true),
            new ShapeCastRequest(QueryShape.Sphere(0.5f), QueryPose.Identity, Vector3.UnitX, 10f, LayerMask: 1u, IncludeSensors: false),
            new ShapeCastRequest(QueryShape.Sphere(0.5f), QueryPose.Identity, Vector3.UnitX, 10f, LayerMask: 0u),
        };
        var castOut = new QueryHit?[3];
        Assert.Equal(2, queries.ShapeCastBatch(castReqs, castOut));
        Assert.Equal(new Entity(22u), castOut[0]!.Value.Entity);
        Assert.Equal(new Entity(122u), castOut[1]!.Value.Entity);
        Assert.Null(castOut[2]);

        var ovReqs = new[]
        {
            new OverlapShapeRequest(QueryShape.Sphere(1f), QueryPose.Identity, LayerMask: 1u, IncludeSensors: true),
            new OverlapShapeRequest(QueryShape.Sphere(1f), QueryPose.Identity, LayerMask: 1u, IncludeSensors: false),
        };
        var ents = new Entity[3];
        var offs = new int[2];
        var cnts = new int[2];
        Assert.Equal(3, queries.OverlapShapeBatch(ovReqs, ents, offs, cnts));
        Assert.Equal([0, 2], offs);
        Assert.Equal([2, 1], cnts);
        Assert.Equal([new Entity(3u), new Entity(4u), new Entity(4u)], ents);
    }

    /// <summary>As a game does that moves its forest or loads the next level.</summary>
    [Fact]
    public void AFullWorldCanBeEmptiedAndFilledAgainInOneStep()
    {
        const int Many = 2000;
        using var world = new JoltPhysicsWorld(new PhysicsWorldOptions(MaxBodies: 2048, WorkerThreads: 1));
        for (var round = 0; round < 6; round++)
        {
            for (var i = 1u; round > 0 && i <= Many; i++) world.DestroyBody(new Entity(i));
            for (var i = 1u; i <= Many; i++)
            {
                Assert.NotEqual(PhysicsConstants.NoBodyHandle, world.CreateBody(new Entity(i), new RigidBodyDesc(
                    RigidBodyKind.Static, false, new(i % 50, round, i / 50), Quaternion.Identity, Vector3.Zero, Vector3.Zero, 0f, RigidBodyFlags.None,
                    BodyDynamicProperties.Default, SurfaceMaterial.Default, QueryShape.Sphere(0.4f))));
            }
            if (round == 3) world.Step(1f / 60f);
        }
        world.Step(1f / 60f);
        Assert.Equal(new Entity(1001u), world.Raycast(new(1f, 10f, 20f), -Vector3.UnitY, 20f)?.Entity);
    }

    [Fact]
    public void ConvexHullBatchQueries_RespectIncludeSensorsFalse()
    {
        using var world = new JoltPhysicsWorld(new PhysicsWorldOptions(MaxBodies: 32, WorkerThreads: 1));
        var sensor = Entity.FromParts(10u, 1u);
        var solid = Entity.FromParts(20u, 1u);

        var baseDesc = new RigidBodyDesc(
            Kind: RigidBodyKind.Static,
            IsPlanar: false,
            Position: Vector3.Zero,
            Rotation: Quaternion.Identity,
            LinearVelocity: Vector3.Zero,
            AngularVelocity: Vector3.Zero,
            Mass: 0f,
            Flags: RigidBodyFlags.None,
            Dynamic: BodyDynamicProperties.Default,
            Surface: SurfaceMaterial.Default,
            Shape3D: QueryShape.Box(0.5f, 1f, 1f));

        world.CreateBody(sensor, baseDesc with
        {
            Position = new Vector3(2f, 0f, 0f),
            Surface = SurfaceMaterial.Default with { Flags = ColliderFlags.Sensor },
        });
        world.CreateBody(solid, baseDesc with { Position = new Vector3(5f, 0f, 0f) });
        world.Step(1f / 60f);

        var castHull = QueryShape.ConvexHull([
            new(-0.4f, -0.4f, -0.4f), new(0.4f, -0.4f, -0.4f),
            new(0f, 0.4f, -0.4f), new(0f, 0f, 0.4f),
        ]);
        var castReqs = new ShapeCastRequest[]
        {
            new(castHull, QueryPose.Identity, Vector3.UnitX, 20f, IncludeSensors: true),
            new(castHull, QueryPose.Identity, Vector3.UnitX, 20f, IncludeSensors: false),
        };
        var castOut = new QueryHit?[2];
        Assert.Equal(2, world.ShapeCastBatch(castReqs, castOut));
        Assert.Equal(sensor, castOut[0]!.Value.Entity);
        Assert.Equal(solid, castOut[1]!.Value.Entity);

        var overlapHull = QueryShape.ConvexHull([
            new(-3f, -1.5f, -1.5f), new(3f, -1.5f, -1.5f),
            new(-3f, 1.5f, -1.5f), new(3f, 1.5f, -1.5f),
            new(-3f, -1.5f, 1.5f), new(3f, -1.5f, 1.5f),
            new(-3f, 1.5f, 1.5f), new(3f, 1.5f, 1.5f),
        ]);
        var ovReqs = new OverlapShapeRequest[]
        {
            new(overlapHull, QueryPose.At(new Vector3(3.5f, 0f, 0f)), IncludeSensors: true),
            new(overlapHull, QueryPose.At(new Vector3(3.5f, 0f, 0f)), IncludeSensors: false),
        };
        var ovEnts = new Entity[8];
        var ovOffsets = new int[2];
        var ovCounts = new int[2];
        Assert.Equal(3, world.OverlapShapeBatch(ovReqs, ovEnts, ovOffsets, ovCounts));
        Assert.Equal([sensor, solid], ovEnts.AsSpan(ovOffsets[0], ovCounts[0]).ToArray());
        Assert.Equal([solid], ovEnts.AsSpan(ovOffsets[1], ovCounts[1]).ToArray());

        // Single queries also honor PhysicsQueryFilter.IncludeSensors = false.
        var noSensors = new PhysicsQueryFilter(IncludeSensors: false);
        Assert.Equal(solid, world.Raycast(Vector3.Zero, Vector3.UnitX, 20f, noSensors)!.Value.Entity);
        Assert.Equal([solid], world.RaycastAll(Vector3.Zero, Vector3.UnitX, 20f, noSensors).Select(static h => h.Entity).ToArray());
        Assert.Equal(solid, world.ShapeCast(in castHull, QueryPose.Identity, Vector3.UnitX, 20f, noSensors)!.Value.Entity);
        Assert.Equal([solid], world.OverlapShape(in overlapHull, QueryPose.At(new Vector3(3.5f, 0f, 0f)), noSensors));
        Assert.Equal([sensor], world.OverlapPoint(new Vector3(2f, 0f, 0f)));
        Assert.Empty(world.OverlapPoint(new Vector3(2f, 0f, 0f), noSensors));
    }

    private sealed class StubPhysicsQueries : PhysicsQueries
    {
        public override QueryHit? Raycast(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null)
        {
            if ((filter?.Mask ?? PhysicsConstants.AllLayers) == 0u) return null;
            var id = (filter?.IncludeSensors ?? true) ? 11u : 111u;
            return new QueryHit(new Entity(id), 1f, Vector3.UnitX, -Vector3.UnitX);
        }
        public override QueryHit[] RaycastAll(Vector3 origin, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null) => [];
        public override QueryHit? ShapeCast(in QueryShape shape, in QueryPose pose, Vector3 direction, float maxDistance, PhysicsQueryFilter? filter = null)
        {
            if ((filter?.Mask ?? PhysicsConstants.AllLayers) == 0u) return null;
            var id = (filter?.IncludeSensors ?? true) ? 22u : 122u;
            return new QueryHit(new Entity(id), 2f, Vector3.UnitX, -Vector3.UnitX);
        }
        public override Entity[] OverlapShape(in QueryShape shape, in QueryPose pose, PhysicsQueryFilter? filter = null)
        {
            if ((filter?.Mask ?? PhysicsConstants.AllLayers) == 0u) return [];
            return (filter?.IncludeSensors ?? true) ? [new Entity(3u), new Entity(4u)] : [new Entity(4u)];
        }
        public override Entity[] OverlapPoint(Vector3 point, PhysicsQueryFilter? filter = null) => [];
        public override QueryHit2D? Raycast2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null) => null;
        public override QueryHit2D[] RaycastAll2D(Vector2 origin, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null) => [];
        public override QueryHit2D? ShapeCast2D(in QueryShape2D shape, in QueryPose2D pose, Vector2 direction, float maxDistance, PhysicsQueryFilter? filter = null) => null;
        public override Entity[] OverlapShape2D(in QueryShape2D shape, in QueryPose2D pose, PhysicsQueryFilter? filter = null) => [];
        public override Entity[] OverlapPoint2D(Vector2 point, PhysicsQueryFilter? filter = null) => [];
        public override PhysicsBodyInfo? GetBody(Entity entity) => null;
        public override PhysicsBodyInfo[] GetBodies() => [];
        public override PhysicsStats GetStats() => default;
    }
}
