using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Physics.Bepu;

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
                (BepuPhysicsPlugin.Instance, new JsonObject { ["workerThreads"] = workerThreads }),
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
}
