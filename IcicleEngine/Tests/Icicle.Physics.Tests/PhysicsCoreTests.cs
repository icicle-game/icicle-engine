using System.Numerics;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

public sealed class PhysicsCoreTests
{
    private static async Task<App> StartPhysicsAppAsync(AppMode mode = AppMode.Play, bool interpolate = true, int workerThreads = 0)
    {
        var cfg = new System.Text.Json.Nodes.JsonObject
        {
            ["interpolate"] = interpolate,
            ["workerThreads"] = workerThreads,
        };
        var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, (JoltPhysicsPlugin.Instance, cfg)],
            Mode: mode,
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        return app;
    }

    private static float[] Vec3(float x, float y, float z) => [x, y, z];
    private static float[] Vec2(float x, float y) => [x, y];
    private static float[] QuatZ(float radians) => [0f, 0f, MathF.Sin(radians * 0.5f), MathF.Cos(radians * 0.5f)];

    [Fact]
    public void PhysicsPlugin_RequiresBackendContract()
    {
        var ex = Assert.Throws<AppBuildError>(() =>
            App.Assemble([TransformPlugin.Instance, VolumePlugin.Instance, PhysicsPlugin.Instance]));
        Assert.Contains(ex.Issues, i => i.Code == "plugin/missing-provider" && i.EntryId == PhysicsContracts.BackendContractId);
    }

    [Fact]
    public async Task DynamicBox_FreeFallsBouncesAndStacksOnStaticGround()
    {
        await using var app = await StartPhysicsAppAsync();
        var w = app.World;

        // Static floor whose top is y = 0.
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(
                ("shape", "box"),
                ("halfExtents", Vec3(20f, 0.5f, 20f)),
                ("friction", 0.6f),
                ("restitution", 0f)));

        // Bouncy sphere dropped from y = 4.
        var bouncy = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-4f, 4f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("linearDamping", 0f)),
            PhysicsComponents.Collider.Init(
                ("shape", "sphere"),
                ("radius", 0.5f),
                ("restitution", 0.75f)));

        // 4-box stack starting gently above the floor (like physics-pile).
        var stack = new Entity[4];
        for (var i = 0; i < 4; i++)
        {
            stack[i] = w.Spawn(
                CoreComponents.Transform.Init(("translation", Vec3(0f, 0.5f + i * 1.004f, 0f))),
                PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
                PhysicsComponents.Collider.Init(
                    ("shape", "box"),
                    ("halfExtents", Vec3(0.5f, 0.5f, 0.5f)),
                    ("friction", 0.6f),
                    ("density", 500f)));
        }

        var sawHit = false;
        var maxReboundY = 0f;
        for (var step = 0; step < 300; step++)
        {
            app.Step(1.0 / 60.0);
            var by = ((float[])w.Get(bouncy, CoreComponents.Transform)!["translation"]!)[1];
            var bvy = ((float[])w.Get(bouncy, PhysicsComponents.Velocity)!["linear"]!)[1];
            if (by < 0.7f && bvy > 1.0f) sawHit = true;
            if (sawHit && by > maxReboundY) maxReboundY = by;
        }

        Assert.True(sawHit, "Expected bouncy sphere to rebound off static floor.");
        Assert.True(maxReboundY > 1.4f, $"Expected clear bounce height, got {maxReboundY}.");

        for (var i = 0; i < 4; i++)
        {
            var pos = (float[])w.Get(stack[i], CoreComponents.Transform)!["translation"]!;
            var expectedY = 0.5f + i;
            Assert.InRange(pos[1], expectedY - 0.1f, expectedY + 0.1f);
            Assert.InRange(pos[0], -0.15f, 0.15f);
            Assert.InRange(pos[2], -0.15f, 0.15f);
        }
    }

    [Fact]
    public async Task AllFive3DConvexShapes_BuildAndSettleOnFloor()
    {
        await using var app = await StartPhysicsAppAsync();
        var w = app.World;

        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(30f, 0.5f, 30f))));

        var sphere = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-6f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)));

        var box = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-3f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f))));

        var capsule = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 2.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "capsule"), ("radius", 0.35f), ("halfHeight", 0.5f)));

        var cylinder = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(3f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "cylinder"), ("radius", 0.5f), ("halfHeight", 0.5f)));

        // Non-origin-centered convex tetrahedron/prism hull to validate center-of-mass compensation.
        Vector3[] hullVerts =
        [
            new(-0.5f, -0.5f, -0.5f),
            new(0.5f, -0.5f, -0.5f),
            new(0.5f, -0.5f, 0.5f),
            new(-0.5f, -0.5f, 0.5f),
            new(-0.4f, 0.5f, -0.4f),
            new(0.4f, 0.5f, -0.4f),
            new(0.4f, 0.5f, 0.4f),
            new(-0.4f, 0.5f, 0.4f),
        ];
        var hull = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(6f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "convexHull")),
            PhysicsComponents.ConvexHull.Init(hullVerts));

        for (var i = 0; i < 180; i++) app.Step(1.0 / 60.0);

        foreach (var e in new[] { sphere, box, capsule, cylinder, hull })
        {
            var handle = (uint)w.Get(e, PhysicsComponents.PhysicsHandle)!["handle"]!;
            Assert.NotEqual(PhysicsConstants.NoBodyHandle, handle);
            var y = ((float[])w.Get(e, CoreComponents.Transform)!["translation"]!)[1];
            Assert.InRange(y, 0.25f, 1.2f);
        }
    }

    [Fact]
    public async Task RigidBody2D_LocksToXYPlane_RotatesOnlyAboutZ_AndIsolatesFrom3D()
    {
        await using var app = await StartPhysicsAppAsync();
        var w = app.World;

        // 2D ground at y = -0.5 (top y = 0).
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody2D.Init(("kind", "static")),
            PhysicsComponents.Collider2D.Init(("shape", "box"), ("halfExtents", Vec2(20f, 0.5f))));

        // Tilted 2D box at z = 0 should tumble around Z only.
        var box2d = w.Spawn(
            CoreComponents.Transform.Init(
                ("translation", Vec3(0f, 3f, 0f)),
                ("rotation", QuatZ(0.8f))),
            PhysicsComponents.RigidBody2D.Init(("kind", "dynamic")),
            PhysicsComponents.Collider2D.Init(("shape", "box"), ("halfExtents", Vec2(0.5f, 0.5f))));

        // 2D convex polygon triangle extruded along Z.
        var polyVerts = new float[][]
        {
            [0f, 0.6f], [-0.6f, -0.4f], [0.6f, -0.4f],
            [0f, 0f], [0f, 0f], [0f, 0f], [0f, 0f], [0f, 0f],
        };
        var poly2d = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(4f, 2f, -2.5f))),
            PhysicsComponents.RigidBody2D.Init(("kind", "dynamic")),
            PhysicsComponents.Collider2D.Init(
                ("shape", "polygon"),
                ("vertices", polyVerts),
                ("vertexCount", 3u)));

        // 3D dynamic box above 2D ground must fall right through it (2D/3D isolation).
        var box3d = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-4f, 2f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "box")));

        for (var i = 0; i < 180; i++) app.Step(1.0 / 60.0);

        var t2 = w.Get(box2d, CoreComponents.Transform)!;
        var pos2 = (float[])t2["translation"]!;
        var rot2 = (float[])t2["rotation"]!;
        Assert.Equal(0f, pos2[2]);
        Assert.Equal(0f, rot2[0]);
        Assert.Equal(0f, rot2[1]);
        Assert.InRange(pos2[1], 0.35f, 0.8f);

        // Physics world holds polygon at z = 0, while ECS Transform preserves visual Z depth (-2.5).
        var queries = w.GetObjectResource<IPhysicsQueries>(PhysicsResources.Queries)!;
        var polyInfo = queries.GetBody(poly2d);
        Assert.NotNull(polyInfo);
        Assert.Equal(0f, polyInfo.Value.Translation.Z);
        var polyTf = (float[])w.Get(poly2d, CoreComponents.Transform)!["translation"]!;
        Assert.Equal(-2.5f, polyTf[2]);
        Assert.InRange(polyTf[1], 0.1f, 0.9f);

        var pos3 = (float[])w.Get(box3d, CoreComponents.Transform)!["translation"]!;
        Assert.True(pos3[1] < -5f, $"Expected 3D box to ignore 2D ground, got y={pos3[1]}.");
    }

    [Fact]
    public async Task CorePhysicsSystemsAreNonExclusiveAndBlockingVolumeSkipsUntouchedChunks()
    {
        Assert.False(SystemAccess.Of(PhysicsStep.PrepareSystem).Exclusive);
        Assert.False(SystemAccess.Of(PhysicsStep.StepSystem).Exclusive);
        Assert.False(SystemAccess.Of(PhysicsStep.WritebackSystem).Exclusive);

        await using var app = await StartPhysicsAppAsync();
        var w = app.World;
        var blocker = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(2f, 1f, 3f))),
            PhysicsComponents.BlockingVolume.Init());

        app.Step(1.0 / 60.0);
        var arch = w.Archetypes.Single(a => a.Has(PhysicsComponents.BlockingVolume));
        var colSlot = arch.GetSlot(PhysicsComponents.Collider);
        var tickAfterFirst = arch.Chunks[0].Ticks[colSlot];

        // Untouched volume must not dirty Collider tick on subsequent fixed steps.
        app.Step(1.0 / 60.0);
        Assert.Equal(tickAfterFirst, arch.Chunks[0].Ticks[colSlot]);

        // Modifying Volume triggers sync on the next fixed step.
        w.Insert(blocker, VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(4f, 1f, 3f))));
        app.Step(1.0 / 60.0);
        Assert.NotEqual(tickAfterFirst, arch.Chunks[0].Ticks[colSlot]);
        var he = (float[])w.Get(blocker, PhysicsComponents.Collider)!["halfExtents"]!;
        Assert.Equal(4f, he[0]);
    }

    [Fact]
    public void NavMeshGridIndexMatchesBruteForceNearestPointExactly()
    {
        // Bake 25 disconnected stepped tiles via public NavMeshBaker so Polys.Count >= 16 triggers the 2D uniform grid index.
        var tris = new List<float>(25 * 2 * 9);
        for (var gz = 0; gz < 5; gz++)
        {
            for (var gx = 0; gx < 5; gx++)
            {
                float x0 = gx * 3f, x1 = x0 + 1.5f;
                float z0 = gz * 3f, z1 = z0 + 1.5f;
                float y = (gx + gz) * 0.2f;
                // Two CCW triangles facing +Y
                tris.AddRange([x0, y, z0, x0, y, z1, x1, y, z1]);
                tris.AddRange([x0, y, z0, x1, y, z1, x1, y, z0]);
            }
        }
        var mesh = Icicle.Physics.Nav.NavMeshBaker.Bake(
            tris.ToArray(),
            new Icicle.Physics.Nav.NavBakeParams(CellSize: 0.5f, AgentRadius: 0.1f));
        Assert.True(mesh.Polys.Count >= 16, $"Expected >= 16 polys to exercise grid index, got {mesh.Polys.Count}.");

        var probes = new Vector3[]
        {
            new(-5f, 0f, -5f),
            new(0.75f, 0f, 0.75f),
            new(2.25f, 0.2f, 2.25f), // tie boundary
            new(4.2f, 3.0f, 6.8f),
            new(25f, -2f, 18f),
            new(6.75f, 0.5f, 3.75f),
        };
        var polys = mesh.Polys;
        foreach (var pt in probes)
        {
            var actual = mesh.NearestPoint(pt.X, pt.Y, pt.Z);
            Assert.NotNull(actual);

            int bestIdx = 0;
            float bestD2 = float.PositiveInfinity, bestX = 0f, bestY = 0f, bestZ = 0f;
            for (var i = 0; i < polys.Count; i++)
            {
                var p = polys[i];
                var cx = Math.Clamp(pt.X, p.MinX, p.MaxX);
                var cz = Math.Clamp(pt.Z, p.MinZ, p.MaxZ);
                var dx = pt.X - cx;
                var dy = pt.Y - p.Y;
                var dz = pt.Z - cz;
                var d2 = dx * dx + dz * dz + dy * dy * 2f;
                if (d2 < bestD2)
                {
                    bestD2 = d2; bestIdx = i; bestX = cx; bestY = p.Y; bestZ = cz;
                }
            }
            Assert.Equal(bestIdx, actual.Value.PolyIndex);
            Assert.Equal(bestX, actual.Value.X);
            Assert.Equal(bestY, actual.Value.Y);
            Assert.Equal(bestZ, actual.Value.Z);
        }
    }
}
