using System.Numerics;
using Icicle.Core;
using Icicle.Physics.Jolt;

namespace Icicle.Physics.Tests;

public sealed class PhysicsCoreTests
{
    private static async Task<App> StartPhysicsAppAsync(AppMode mode = AppMode.Play, bool interpolate = true, int workerThreads = 0, int maxBodies = 10240, SystemDefinition? more = null)
    {
        var cfg = new System.Text.Json.Nodes.JsonObject
        {
            ["interpolate"] = interpolate,
            ["workerThreads"] = workerThreads,
            ["maxBodies"] = maxBodies,
        };
        var app = App.Create(new AppOptions(
            Plugins: [TransformPlugin.Instance, VolumePlugin.Instance, (JoltPhysicsPlugin.Instance, cfg), new PluginDefinition("test", register: more is null ? [] : [more])],
            Mode: mode,
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        return app;
    }

    private static float[] Vec3(float x, float y, float z) => [x, y, z];
    private static float[] Vec2(float x, float y) => [x, y];
    private static float[] QuatZ(float radians) => [0f, 0f, MathF.Sin(radians * 0.5f), MathF.Cos(radians * 0.5f)];

    [Fact]
    public async Task TheDevConsoleSetsGravityOverThatOfTheScene()
    {
        await using var app = App.Create(new AppOptions([TransformPlugin.Instance, VolumePlugin.Instance, JoltPhysicsPlugin.Instance, DevConsolePlugin.Instance], ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        var ball = app.World.Spawn(
            CoreComponents.Transform.Init(("translation", new[] { 0f, 10f, 0f })),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)));
        float Fall()
        {
            for (var i = 0; i < 10; i++) app.Step(1.0 / 60);
            return ((float[])app.World.Get(ball, PhysicsComponents.Velocity)!["linear"]!)[1];
        }

        Assert.True(Fall() < -1f);
        var console = app.World.GetObjectResource(DevConsole.Resource)!;
        Assert.Equal("physics.gravity = 0 20 0", Assert.Single(console.Run("physics.gravity 0 20 0")).Text);
        Assert.True(Fall() > 1f);
        Assert.Equal(new Vector3(0f, -9.81f, 0f), app.World.Resource<Gravity>().Value);
        console.Run("reset all");
        Assert.True(Fall() < 1.5f);
    }

    [Fact]
    public async Task SceneTransitionRetiresJoltBodiesAfterEachSwitch()
    {
        static string Scene(int x) => $"""
            format = "icicle.scene@1"
            [components]
            "icicle.Transform" = 1
            "icicle.RigidBody" = 1
            "icicle.Collider" = 1
            [[entities]]
            id = "player"
            [entities.components."icicle.Transform"]
            translation = [{x}, 0, 0]
            [entities.components."icicle.RigidBody"]
            kind = "static"
            [entities.components."icicle.Collider"]
            shape = "box"
            halfExtents = [0.5, 0.5, 0.5]
            """;
        var source = MemoryAssetSource.FromText("game.files", new Dictionary<string, string>
        {
            ["east.scene"] = Scene(3), ["west.scene"] = Scene(-3),
        });
        await using var app = App.Create(new AppOptions(Plugins: [TransformPlugin.Instance, VolumePlugin.Instance,
            JoltPhysicsPlugin.Instance, new PluginDefinition("game.level", register: [source])]));
        await app.StartAsync();
        var queries = app.World.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;
        using var levels = new SceneTransition(app.World);
        for (int i = 0; i < 20; i++)
        {
            bool east = i % 2 == 0;
            levels.Request(east ? "icicle.scene:east.scene" : "icicle.scene:west.scene");
            await app.Assets.SettledAsync();
            app.Step(0);
            levels.Update();
            Assert.True(levels.State == SceneTransitionState.Active, levels.Error);
            app.Step(1.0 / 60);
            var ray = east ? Vector3.UnitX : -Vector3.UnitX;
            Assert.Equal(1, queries.GetStats().Bodies);
            Assert.Null(queries.Raycast(Vector3.Zero, -ray, 10));
            Assert.Equal(Assert.Single(levels.Entities), queries.Raycast(Vector3.Zero, ray, 10)?.Entity);
        }
        levels.Dispose();
        app.Step(1.0 / 60);
        Assert.Equal(0, queries.GetStats().Bodies);
    }

    /// <summary>A floor of tiles, one high, as a Game makes one in code.</summary>
    private static uint TileFloor(App app, int width)
    {
        var set = app.Assets.Create("icicle.tileSet:#set", new TileSet("Assets/Test.png", [new(1, new(0, 0, 1, 1), Solid: true), new(2, new(0, 0, 1, 1))]));
        return app.Assets.Create("icicle.tileMap:#floor", new TileMap(width, 8, ["Ground"], tileSetHandle: set).Paint(0, new(0, 0, width, 1), 1), [set]);
    }

    private static List<(Entity Entity, Transform At, Vector2 Half)> TileColliders(World world)
    {
        var found = new List<(Entity, Transform, Vector2)>();
        foreach (var (entity, _, at, collider) in Query<TileMapPiece, Transform, Collider2D>.In(world)) found.Add((entity, at, collider.HalfExtents));
        return [.. found.OrderBy(static one => one.Item2.Translation.X)];
    }

    private static Entity Ball(World world, float x) => world.Spawn(
        new Transform(new Vector3(x, 2f, 0f)), new RigidBody2D { Kind = RigidBodyKind.Dynamic },
        new Collider2D { Shape = ColliderShape2DKind.Circle, Radius = 0.5f, Friction = 0f }, new Velocity2D { Linear = new Vector2(4f, 0f) });

    [Fact]
    public async Task ATileMapHoldsAMovingBodyAcrossItsBlocksAndNoLongerWhereItsAreaIsNot()
    {
        await using var app = await StartPhysicsAppAsync(interpolate: false);
        var world = app.World;
        var level = world.Spawn(new Transform(), new TileMapInstance { Map = TileFloor(app, 48), AreaCenter = new(16f, 4f), AreaSize = new(12f, 8f) });
        app.Step(1.0 / 60);
        Assert.Equal([(new Vector3(8f, 0.5f, 0f), new Vector2(8f, 0.5f)), (new Vector3(24f, 0.5f, 0f), new Vector2(8f, 0.5f))], TileColliders(world).Select(static one => (one.At.Translation, one.Half)));
        var left = TileColliders(world)[0].Entity;
        var ball = Ball(world, 13f);
        for (var i = 0; i < 120; i++) app.Step(1.0 / 60);
        var at = world.Get<Transform>(ball).Translation;
        Assert.True(at.X > 17f);
        Assert.InRange(at.Y, 1.45f, 1.55f);

        world.Set(level, world.Get<TileMapInstance>(level) with { AreaCenter = new(1f, 1f), AreaSize = new(2f, 2f) });
        for (var i = 0; i < 60; i++) app.Step(1.0 / 60);
        Assert.Equal(left, Assert.Single(TileColliders(world)).Entity);
        Assert.True(world.Get<Transform>(ball).Translation.Y < 0f);

        world.Set(level, world.Get<TileMapInstance>(level) with { Solid = false });
        app.Step(1.0 / 60);
        Assert.Empty(TileColliders(world));
    }

    [Fact]
    public async Task TheTilesAreWhereTheEntityOfTheirMapIsAndGoWithIt()
    {
        await using var app = await StartPhysicsAppAsync(interpolate: false);
        var world = app.World;
        var level = world.Spawn(new Transform(new Vector3(10f, 5f, 0f), Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.PI / 2f), new Vector3(2f)), new TileMapInstance { Map = TileFloor(app, 16) });
        app.Step(1.0 / 60);
        // It stands on end: from 5 m up to 37 m, and 2 m to the left of the Entity.
        var queries = world.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;
        Assert.Equal(4f, queries.Raycast2D(new Vector2(14f, 36.5f), -Vector2.UnitX, 50f)!.Value.Distance, 1e-3f);
        Assert.Null(queries.Raycast2D(new Vector2(14f, 37.5f), -Vector2.UnitX, 50f));
        world.Set(level, new Transform());
        app.Step(1.0 / 60);
        Assert.Equal(new Vector3(8f, 0.5f, 0f), Assert.Single(TileColliders(world)).At.Translation);
        world.Despawn(level);
        app.Step(1.0 / 60);
        Assert.Empty(TileColliders(world));
    }

    [Fact]
    public async Task AMapWithAWrongAreaLeavesNoTilesOfTheOthersBehind()
    {
        await using var app = await StartPhysicsAppAsync();
        var world = app.World;
        var floor = TileFloor(app, 32);
        world.Spawn(new Transform(), new TileMapInstance { Map = floor });
        var wrong = world.Spawn(new Transform(), new TileMapInstance { Map = floor, AreaSize = new(4f, -1f) });
        for (var i = 0; i < 3; i++)
        {
            Assert.Contains("has an area of <4, -1>", Assert.ThrowsAny<Exception>(() => app.Step(1.0 / 60)).ToString());
            Assert.Empty(TileColliders(world));
        }
        world.Set(wrong, world.Get<TileMapInstance>(wrong) with { AreaSize = default });
        app.Step(1.0 / 60);
        Assert.Equal(4, TileColliders(world).Count);
    }

    [Fact]
    public async Task ATileMapWithoutATileSetSaysSoOnce()
    {
        await using var app = await StartPhysicsAppAsync();
        var map = new TileMap(16, 8, ["Ground"]);
        void Show(TileMap next)
        {
            var handle = app.Assets.Create("icicle.tileMap:#floor", next);
            app.World.Spawn(new Transform(), new TileMapInstance { Map = handle });
            for (var i = 0; i < 3; i++) app.Step(1.0 / 60);
        }
        string[] Said() => [.. app.Log.Read(0, LogLevel.Warn).Records.Select(static record => record.Message)];
        // Nothing is missing from a map without tiles.
        Show(map);
        Assert.Empty(Said());
        Show(map = map.Paint(0, new(0, 0, 16, 1), 1));
        Show(map.Paint(0, new(0, 1, 4, 1), 1));
        Assert.Equal("The Tile Map \"icicle.tileMap:#floor\" has no Tile Set, so none of its tiles are there. Code that makes a map gives it one with tileSetHandle.", Assert.Single(Said()));
    }

    [Theory]
    [InlineData("icicle.tiles.colliders", CoreSchedules.First)]
    [InlineData("icicle.followCamera", CoreSchedules.PostUpdate)]
    public async Task AGameThatHasNoneOfThemAllocatesNothingForTileMapsAndFollowCameras(string system, string on)
    {
        var bytes = new SystemAllocations(system, on);
        await using var app = App.Create(new AppOptions(
            Plugins: [bytes.After, TransformPlugin.Instance, VolumePlugin.Instance, JoltPhysicsPlugin.Instance, bytes.Before], ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        Assert.Equal(0L, bytes.Of(app));
    }

    [Fact]
    public async Task TheTilesAroundAPlayerGoBackWithTheSteps()
    {
        var follow = SystemDefinition.Define("test.follow", on: CoreSchedules.Update, run: static (Query<Mut<TileMapInstance>> levels, Query<Velocity2D, Transform> balls) =>
        {
            foreach (var (_, level) in levels)
            foreach (var (_, at) in balls) level.Value = level.Value with { AreaCenter = new(at.Translation.X, at.Translation.Y) };
        });
        await using var app = await StartPhysicsAppAsync(more: follow);
        var world = app.World;
        world.Spawn(new Transform(), new TileMapInstance { Map = TileFloor(app, 64), AreaCenter = new(3f, 2f), AreaSize = new(8f, 8f) });
        app.Step(0.0);
        var ball = Ball(world, 3f);
        app.Step(1.0 / 60);
        var (test, blocks) = (new SyncTest(app, 9), new HashSet<string>());
        for (var step = 0; step < 500; step++)
        {
            test.BeforeStep();
            app.Step(1.0 / 60);
            var different = test.AfterStep();
            Assert.True(different is null, $"Step {step}: {string.Join('\n', (different ?? []).Take(4))}");
            blocks.Add(string.Join(' ', TileColliders(world).Select(static one => one.At.Translation.X)));
            if (step > 30) Assert.InRange(world.Get<Transform>(ball).Translation.Y, 1.45f, 1.55f);
        }
        Assert.Equal((500, 0), (test.Compared, test.Restarts));
        Assert.Equal(["8", "8 24", "24", "24 40"], blocks);
    }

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
        var queries = w.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;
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
    public async Task ARefusedBodyIsTriedAgainWhenItChangesNotWhenItsNeighbourMoves()
    {
        await using var app = await StartPhysicsAppAsync();
        var w = app.World;
        Vector3[] points = [Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero];
        Entity Spawn(Vector3[] hull, float x) => w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(x, 0f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "convexHull")),
            PhysicsComponents.ConvexHull.Init(hull));
        var refused = Spawn(points, 0f);
        var falling = Spawn([Vector3.Zero, Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ], 5f);
        app.Step(1.0 / 60.0);
        var queries = w.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;
        Assert.Null(queries.GetBody(refused));
        Assert.NotNull(queries.GetBody(falling));

        // The World is not told of the new points, so only another try would find them.
        (points[1], points[2], points[3]) = (Vector3.UnitX, Vector3.UnitY, Vector3.UnitZ);
        for (var i = 0; i < 3; i++) app.Step(1.0 / 60.0);
        Assert.Null(queries.GetBody(refused));

        w.Insert(refused, CoreComponents.Transform.Init(("scale", Vec3(2f, 2f, 2f))));
        app.Step(1.0 / 60.0);
        Assert.NotNull(queries.GetBody(refused));
    }

    [Fact]
    public async Task ABodyRefusedForItsPositionOrForWantOfRoomIsTriedAgainWhenThatChanges()
    {
        await using var app = await StartPhysicsAppAsync(maxBodies: 1);
        var w = app.World;
        ComponentInit At(float x) => CoreComponents.Transform.Init(("translation", Vec3(x, 0f, 0f)));
        Entity Spawn(float x) => w.Spawn(
            At(x),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "sphere"), ("radius", 0.5f)));
        var body = Spawn(float.NaN);
        app.Step(1.0 / 60.0);
        var queries = w.GetObjectResource<PhysicsQueries>(PhysicsResources.Queries)!;
        Assert.Null(queries.GetBody(body));
        w.Insert(body, At(0f));
        app.Step(1.0 / 60.0);
        Assert.NotNull(queries.GetBody(body));

        // Another archetype, so that what happens to the first body does not mark this one as changed.
        var second = Spawn(5f);
        w.Insert(second, CoreComponents.SceneId.Init("second"));
        app.Step(1.0 / 60.0);
        Assert.Null(queries.GetBody(second));
        w.Despawn(body);
        app.Step(1.0 / 60.0);
        Assert.NotNull(queries.GetBody(second));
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
