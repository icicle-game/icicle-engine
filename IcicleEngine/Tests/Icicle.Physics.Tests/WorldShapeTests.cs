using System.Numerics;
using Icicle.Core;
using Icicle.Physics.Jolt;
using Icicle.Physics.Nav;

namespace Icicle.Physics.Tests;

/// <summary>The Physics World and the NavMesh see one and the same shape for a Collider: the one its Transform scales.</summary>
public sealed class WorldShapeTests
{
    private const double Dt = 1.0 / 60;

    // A ramp that rises from y = 0 at x = -1 to y = 1 at x = 1.
    private static readonly Vector3[] Ramp = [new(-1, 0, -1), new(-1, 0, 1), new(1, 0, -1), new(1, 0, 1), new(1, 1, -1), new(1, 1, 1)];

    private static async Task<App> StartAsync()
    {
        var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, JoltPhysicsPlugin.Instance],
            Mode: AppMode.Play,
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        return app;
    }

    private static PhysicsQueries Queries(App app) => app.World.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;

    private static ComponentInit At(Vector3 position, Vector3 scale, Quaternion? rotation = null) =>
        CoreComponents.Transform.Init(new Transform(position, rotation ?? Quaternion.Identity, scale));

    private static ComponentInit Body(string kind = "static") => PhysicsComponents.RigidBody.Init(("kind", kind), ("gravityScale", 0f));

    private static ComponentInit Shape(string shape) => PhysicsComponents.Collider.Init(("shape", shape));

    private static Vector3 PositionOf(App app, Entity entity)
    {
        var at = (float[])app.World.Get(entity, CoreComponents.Transform)!["translation"]!;
        return new Vector3(at[0], at[1], at[2]);
    }

    /// <summary>The highest point of the triangles above or below (x, z), as a ray from above would find it.</summary>
    private static float? TopOf(float[] triangles, float x, float z)
    {
        float? top = null;
        for (var i = 0; i < triangles.Length; i += 9)
        {
            Vector3 a = new(triangles.AsSpan(i, 3)), b = new(triangles.AsSpan(i + 3, 3)), c = new(triangles.AsSpan(i + 6, 3));
            var area = (b.X - a.X) * (c.Z - a.Z) - (b.Z - a.Z) * (c.X - a.X);
            if (MathF.Abs(area) < 1e-7f) continue;
            var v = ((x - a.X) * (c.Z - a.Z) - (z - a.Z) * (c.X - a.X)) / area;
            var w = ((b.X - a.X) * (z - a.Z) - (b.Z - a.Z) * (x - a.X)) / area;
            if (v < 0 || w < 0 || v + w > 1) continue;
            var y = a.Y + v * (b.Y - a.Y) + w * (c.Y - a.Y);
            if (top is null || y > top) top = y;
        }
        return top;
    }

    public static TheoryData<string> Floors => ["scaled box", "scaled ramp", "mirrored ramp", "hull of a lattice", "hull of a cloud", "child of a scaled Entity", "disabled blocker", "ground"];

    [Theory]
    [MemberData(nameof(Floors))]
    public async Task TheNavMeshIsBakedFromTheSurfaceARaycastHits(string floor)
    {
        await using var app = await StartAsync();
        var w = app.World;
        var turned = Quaternion.CreateFromYawPitchRoll(0.4f, 0.2f, -0.1f);
        switch (floor)
        {
            case "scaled box":
                w.Spawn(At(new(1, 2, 0), new(5, 0.5f, 2), turned), Body(), Shape("box"));
                break;
            case "scaled ramp":
                w.Spawn(At(new(0, 1, 1), new(3, 2, 1.5f), turned), Body(), Shape("convexHull"), PhysicsComponents.ConvexHull.Init(Ramp));
                break;
            case "mirrored ramp":
                w.Spawn(At(new(0, 1, 0), new(-3, 1, 2)), Body(), Shape("convexHull"), PhysicsComponents.ConvexHull.Init(Ramp));
                break;
            case "hull of a lattice":
                Vector3[] lattice = [.. Enumerable.Range(0, 64).Select(static i => new Vector3(i % 4, i / 4 % 4, i / 16) - new Vector3(1.5f))];
                w.Spawn(At(new(0, 1, 1), new(2, 0.7f, 1.3f), turned), Body(), Shape("convexHull"), PhysicsComponents.ConvexHull.Init(lattice));
                break;
            case "hull of a cloud":
                var random = new Random(5);
                Vector3 Point() => Vector3.Normalize(new Vector3(random.NextSingle() - 0.5f, random.NextSingle() - 0.5f, random.NextSingle() - 0.5f));
                Vector3[] cloud = [.. Enumerable.Range(0, 120).Select(_ => Point())];
                w.Spawn(At(new(0, 1, 1), new(3, 1, 4), turned), Body(), Shape("convexHull"), PhysicsComponents.ConvexHull.Init(cloud));
                break;
            case "child of a scaled Entity":
                var parent = w.Spawn(At(default, new(4, 1, 4)));
                w.Spawn(At(default, Vector3.One), CoreComponents.ChildOf.Init(("parent", parent)), Body(), Shape("box"));
                break;
            case "ground":
                var hills = new TerrainField(64).Raise(new(2, 1), 6, 2).Raise(new(-4, 3), 5, -1.5f);
                w.Spawn(At(new(1, 2, 0), Vector3.One), Body(), Shape("heightField"), new ComponentInit(PhysicsComponents.HeightField, new HeightField(hills)));
                break;
            case "disabled blocker":
                w.Spawn(At(default, new(4, 1, 4)), VolumeComponents.Volume.Init(("shape", "box"), ("flags", 0u)), PhysicsComponents.BlockingVolume.Init());
                break;
        }
        app.Step(Dt);

        var triangles = NavGeometry.CollectStaticColliderTriangles(w);
        var hits = 0;
        for (var x = -6.03f; x < 9; x += 0.37f)
        {
            for (var z = -6.07f; z < 9; z += 0.41f)
            {
                var hit = Queries(app).Raycast(new Vector3(x, 20, z), -Vector3.UnitY, 40);
                var top = TopOf(triangles, x, z);
                Assert.True(
                    hit is null ? top is null : top is not null && MathF.Abs(20 - hit.Value.Distance - top.Value) < 0.01f,
                    $"At ({x}, {z}) the ray hits y={20 - hit?.Distance} and the NavMesh has y={top}.");
                if (hit is not null) hits++;
            }
        }
        Assert.Equal(floor is not ("child of a scaled Entity" or "disabled blocker"), hits > 20);
    }

    [Theory]
    [InlineData("sphere")]
    [InlineData("capsule")]
    [InlineData("cylinder")]
    public async Task TheNavMeshFollowsTheSurfaceOfARoundCollider(string shape)
    {
        await using var app = await StartAsync();
        var w = app.World;
        w.Spawn(At(new(0.5f, 1, -0.5f), new(4, 5, 3), Quaternion.CreateFromYawPitchRoll(0.4f, 0.5f, -0.3f)), Body(), Shape(shape));
        app.Step(Dt);

        var triangles = NavGeometry.CollectStaticColliderTriangles(w);
        float? Hit(float x, float z) => 20 - Queries(app).Raycast(new Vector3(x, 20, z), -Vector3.UnitY, 40)?.Distance;
        var (inside, outside) = (0, 0);
        for (var x = -5.03f; x < 6; x += 0.17f)
        {
            for (var z = -6.07f; z < 6; z += 0.19f)
            {
                // Flat faces stand in for the round ones, so the last few centimetres of the outline are left out.
                float?[] around = [Hit(x - 0.06f, z), Hit(x + 0.06f, z), Hit(x, z - 0.06f), Hit(x, z + 0.06f)];
                var top = TopOf(triangles, x, z);
                if (around.All(static y => y is null) && Hit(x, z) is null)
                {
                    Assert.True(top is null, $"At ({x}, {z}) the ray hits nothing and the NavMesh has y={top}.");
                    outside++;
                }
                else if (around.All(static y => y is not null))
                {
                    // On a steep side a small gap between the two surfaces is a long way down, so the gap itself is measured.
                    var hit = Queries(app).Raycast(new Vector3(x, 20, z), -Vector3.UnitY, 40)!.Value;
                    var gap = top is null ? float.MaxValue : MathF.Abs(20 - hit.Distance - top.Value) * hit.Normal.Y;
                    Assert.True(gap < 0.03f, $"At ({x}, {z}) the ray hits y={20 - hit.Distance} and the NavMesh has y={top}.");
                    inside++;
                }
            }
        }
        Assert.True(inside > 300 && outside > 300, $"{inside} points on the Collider and {outside} beside it.");
    }

    [Theory]
    [InlineData("box", 1f, 1.5f, 0.25f)]
    [InlineData("sphere", 1.5f, 1.5f, 1.5f)]
    [InlineData("capsule", 1f, 2.5f, 1f)]
    [InlineData("cylinder", 1f, 1.5f, 1f)]
    public async Task AColliderFollowsTheScaleOfItsTransform(string shape, float x, float y, float z)
    {
        await using var app = await StartAsync();
        app.World.Spawn(At(default, new(-2, 3, 0.5f)), Body(), Shape(shape));
        app.Step(Dt);

        float Reach(Vector3 axis) => 10 - Queries(app).Raycast(axis * 10, -axis, 20)!.Value.Distance;
        Assert.Equal([x, y, z], [Reach(Vector3.UnitX), Reach(Vector3.UnitY), Reach(Vector3.UnitZ)], static (a, b) => MathF.Abs(a - b) < 1e-3f);
    }

    [Theory]
    [InlineData("box", 1f, 1.5f)]
    [InlineData("circle", 1.5f, 1.5f)]
    [InlineData("capsule", 1f, 2.5f)]
    [InlineData("polygon", 2f, 3f)]
    public async Task A2DColliderFollowsTheScaleOfItsTransformInXAndY(string shape, float x, float y)
    {
        await using var app = await StartAsync();
        app.World.Spawn(
            At(default, new(-2, 3, 9)),
            PhysicsComponents.RigidBody2D.Init(("kind", "static")),
            PhysicsComponents.Collider2D.Init(
                ("shape", shape),
                ("vertexCount", 4u),
                ("vertices", new float[][] { [-1f, 0f], [0f, -1f], [1f, 0f], [0f, 1f], [0f, 0f], [0f, 0f], [0f, 0f], [0f, 0f] })));
        app.Step(Dt);

        float Reach(Vector2 axis) => 10 - Queries(app).Raycast2D(axis * 10, -axis, 20)!.Value.Distance;
        Assert.Equal([x, y], [Reach(Vector2.UnitX), Reach(Vector2.UnitY)], static (a, b) => MathF.Abs(a - b) < 1e-3f);
    }

    [Theory]
    [InlineData("static")]
    [InlineData("kinematic")]
    [InlineData("dynamic")]
    public async Task ChangingTheScaleRebuildsTheBodyBeforeTheNextPhysicsStep(string kind)
    {
        await using var app = await StartAsync();
        var w = app.World;
        var ball = w.Spawn(
            At(default, Vector3.One), Body(kind), Shape("sphere"), PhysicsComponents.Velocity.Init(("linear", new[] { 0f, 6f, 0f })));
        app.Step(Dt);
        uint Handle() => (uint)w.Get(ball, PhysicsComponents.PhysicsHandle)!["handle"]!;
        float Radius() => 10 - Queries(app).Raycast(new(10, PositionOf(app, ball).Y, 0), -Vector3.UnitX, 20)!.Value.Distance;
        var handle = Handle();
        w.Insert(ball, CoreComponents.Transform.Init(("scale", new[] { 1f, 1f, 1f })));
        app.Step(Dt);
        Assert.Equal(handle, Handle());

        var before = PositionOf(app, ball);
        w.Insert(ball, CoreComponents.Transform.Init(("scale", new[] { 1f, 4f, 1f })));
        app.Step(Dt);

        Assert.Equal(2f, Radius(), 1e-3f);
        Assert.Equal(before.Y + (kind == "dynamic" ? 0.1f : 0f), PositionOf(app, ball).Y, 1e-3f);
    }

    [Fact]
    public async Task AHullThatGrowsFromScaleZeroGetsItsBodyWhenItHasAVolume()
    {
        await using var app = await StartAsync();
        var ramp = app.World.Spawn(At(default, Vector3.Zero), Body(), Shape("convexHull"), PhysicsComponents.ConvexHull.Init(Ramp));
        app.Step(Dt);
        Assert.Null(Queries(app).Raycast(new(0, 9, 0), -Vector3.UnitY, 20));
        Assert.Empty(NavGeometry.CollectStaticColliderTriangles(app.World));

        app.World.Insert(ramp, CoreComponents.Transform.Init(("scale", new[] { 1f, 2f, 1f })));
        app.Step(Dt);
        Assert.Equal(8f, Queries(app).Raycast(new(0, 9, 0), -Vector3.UnitY, 20)!.Value.Distance, 1e-3f);
    }

    [Fact]
    public async Task ABodyRebuiltByItsScaleKeepsTheForcesOfItsPhysicsVolume()
    {
        await using var app = await StartAsync();
        var w = app.World;
        w.Spawn(
            At(default, Vector3.One),
            VolumeComponents.Volume.Init(("halfExtents", new[] { 5f, 5f, 5f })),
            PhysicsComponents.PhysicsVolume.Init(("gravityScale", 0f), ("flags", (uint)PhysicsVolumeFlags.OverrideGravity), ("gravity", new[] { 0f, 0f, 0f })));
        var ball = w.Spawn(At(default, Vector3.One), PhysicsComponents.RigidBody.Init(("kind", "dynamic")), Shape("sphere"));
        for (var i = 0; i < 60; i++)
        {
            if (i % 5 == 0) w.Insert(ball, CoreComponents.Transform.Init(("scale", new[] { 1f + i, 1f, 1f })));
            app.Step(Dt);
        }
        Assert.Equal(0f, PositionOf(app, ball).Y, 1e-3f);
    }

    [Theory]
    [InlineData("box")]
    [InlineData("sphere")]
    public async Task ABlockingVolumeIsInTheNavMeshAsItsVolumeIsBeforePhysicsHasRun(string shape)
    {
        await using var app = await StartAsync();
        var w = app.World;
        w.Spawn(
            At(default, Vector3.One),
            VolumeComponents.Volume.Init(("shape", shape), ("halfExtents", new[] { 3f, 1f, 3f }), ("radius", 3f)),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.BlockingVolume.Init());

        var spawned = NavGeometry.CollectStaticColliderTriangles(w);
        app.Step(Dt);

        Assert.NotEmpty(spawned);
        Assert.Equal(NavGeometry.CollectStaticColliderTriangles(w), spawned);
    }

    [Fact]
    public async Task ABlockingVolumeBlocksOnlyWhileItsVolumeIsEnabled()
    {
        await using var app = await StartAsync();
        var w = app.World;
        var wall = w.Spawn(At(default, Vector3.One), VolumeComponents.Volume.Init(("shape", "box")), PhysicsComponents.BlockingVolume.Init());
        foreach (var enabled in new[] { true, false, true })
        {
            w.Insert(wall, VolumeComponents.Volume.Init(("flags", enabled ? 1u : 0u)));
            app.Step(Dt);
            Assert.Equal(enabled, Queries(app).Raycast(new(0, 9, 0), -Vector3.UnitY, 20) is not null);
            Assert.Equal(enabled, NavGeometry.CollectStaticColliderTriangles(w).Length > 0);
        }
    }
}
