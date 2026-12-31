using System.Diagnostics;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Nature;
using Icicle.Physics.Jolt;
using Icicle.Render;

namespace Icicle.Physics.Tests;

/// <summary>Bodies, characters and rays on the ground of a Terrain.</summary>
public sealed class GroundTests
{
    private static Task<App> StartAsync(params PluginRef[] more) => StartAsync(10240, more);

    private static async Task<App> StartAsync(int maxBodies, params PluginRef[] more)
    {
        var app = App.Create(new AppOptions([RenderPlugins.Default, (JoltPhysicsPlugin.Instance, new JsonObject { ["maxBodies"] = maxBodies }), TerrainPlugin.Instance, .. more], ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        return app;
    }

    /// <summary>Hills up to 5 m high with slopes that a person can walk.</summary>
    private static TerrainField Hills => new TerrainField(128).Raise(new(10f, 5f), 25f, 5f).Raise(new(-20f, -15f), 20f, -3f).Raise(new(30f, -30f), 12f, 2f);

    private static Entity Ground(App app, AssetHandle heights, Vector3 at = default) => app.World.Spawn(
        new Transform(at), new Terrain { Heights = heights }, new RigidBody { Kind = RigidBodyKind.Static }, new Collider { Shape = ColliderShapeKind.HeightField, Friction = 0.6f });

    private static Entity Ground(App app, TerrainField heights, Vector3 at = default) => Ground(app, app.Assets.Create("icicle.terrain:#hills", heights), at);

    private static Entity Ball(App app, Vector3 at) => app.World.Spawn(
        new Transform(at), new RigidBody { Kind = RigidBodyKind.Dynamic }, new Collider { Shape = ColliderShapeKind.Sphere, Radius = 0.5f });

    private static void Run(App app, float seconds)
    {
        for (var i = 0; i < seconds * 60f; i++) app.Step(1.0 / 60);
    }

    private static Vector3 Place(App app, Entity body) => app.World.Get<Transform>(body).Translation;

    [Fact]
    public async Task ARayHitsTheGroundWhereItIsDrawn()
    {
        await using var app = await StartAsync();
        var (hills, at) = (Hills.Raise(new(64f, 40f), 12f, 4f).Raise(new(-20f, 64f), 12f, 4f), new Vector3(7f, 2f, -4f));
        var ground = Ground(app, hills, at);
        Run(app, 0.1f);
        var physics = app.World.Resource<PhysicsQueries>();
        for (var x = -63.9f; x < 64f; x += 3.17f)
        for (var z = -63.8f; z < 64f; z += 2.93f)
        {
            var hit = physics.Raycast(at + new Vector3(x, 50f, z), -Vector3.UnitY, 100f);
            Assert.Equal(ground, hit?.Entity);
            Assert.Equal(hills.HeightAt(x, z), hit!.Value.Point.Y - at.Y, 0.002f);
            Assert.True(hit.Value.Normal.Y > 0.7f);
        }
        foreach (var (x, z) in new[] { (63.9f, 40f), (-20f, 63.9f) })
        {
            Assert.True(hills.HeightAt(x, z) > 3f);
            Assert.Equal(hills.HeightAt(x, z), physics.Raycast(at + new Vector3(x, 50f, z), -Vector3.UnitY, 100f)!.Value.Point.Y - at.Y, 0.002f);
        }
        Assert.Null(physics.Raycast(at + new Vector3(64.2f, 50f, 0f), -Vector3.UnitY, 100f));
        // A sphere that is swept along meets the hill at its side.
        var swept = physics.ShapeCast(QueryShape.Sphere(0.5f), new QueryPose(at + new Vector3(-30f, 2.5f, 5f), Quaternion.Identity), Vector3.UnitX, 60f);
        Assert.Equal(ground, swept?.Entity);
        Assert.True(swept!.Value.Normal.X < -0.05f);
        Assert.Contains(ground, physics.OverlapShape(QueryShape.Sphere(0.5f), new QueryPose(at + new Vector3(10f, hills.HeightAt(10f, 5f) + 0.3f, 5f), Quaternion.Identity)));
    }

    [Fact]
    public async Task ABallRollsDownIntoTheHollow()
    {
        await using var app = await StartAsync();
        var hills = Hills;
        Ground(app, hills);
        var ball = Ball(app, new(-12f, hills.HeightAt(-12f, -15f) + 0.6f, -15f));
        for (var i = 0; i < 1200; i++)
        {
            app.Step(1.0 / 60);
            var at = Place(app, ball);
            Assert.InRange(new Vector2(at.X + 20f, at.Z + 15f).Length(), 0f, 9f);
            Assert.InRange(at.Y - hills.HeightAt(at.X, at.Z), 0.45f, 0.62f);
        }
        Assert.InRange(Place(app, ball).Y, -2.6f, -2f);
    }

    // The edges between the triangles of level ground must not catch what slides over them.
    [Fact]
    public async Task ACrateSlidesOverLevelGroundWithoutABump()
    {
        await using var app = await StartAsync();
        app.World.Spawn(new Transform(), new Terrain { Heights = app.Assets.Create("icicle.terrain:#flat", new TerrainField(128)) },
            new RigidBody { Kind = RigidBodyKind.Static }, new Collider { Shape = ColliderShapeKind.HeightField, Friction = 0f });
        var crate = app.World.Spawn(new Transform(new Vector3(-50f, 0.41f, 0.3f)), new RigidBody { Kind = RigidBodyKind.Dynamic, LinearDamping = 0f }, new Collider { HalfExtents = new(0.4f), Friction = 0f },
            new Velocity { Linear = new(10f, 0f, 1.3f) });
        Run(app, 1f);
        for (var i = 0; i < 400; i++)
        {
            app.Step(1.0 / 60);
            Assert.Equal(0.4f, Place(app, crate).Y, 0.03f);
            Assert.Equal(10f, app.World.Get<Velocity>(crate).Linear.X, 0.01f);
            Assert.Equal(1.3f, app.World.Get<Velocity>(crate).Linear.Z, 0.01f);
            Assert.True(app.World.Get<Velocity>(crate).Angular.Length() < 0.02f);
        }
    }

    [Fact]
    public async Task ACharacterWalksOverTheHill()
    {
        await using var app = await StartAsync();
        var hills = Hills;
        Ground(app, hills);
        var person = app.World.Spawn(new Transform(new Vector3(-25f, hills.HeightAt(-25f, 5f) + 0.95f, 5f)), new CharacterController(), new CharacterMove { Velocity = new(4f, 0f, 0f) });
        Run(app, 0.5f);
        var highest = 0f;
        for (var i = 0; i < 900; i++)
        {
            app.Step(1.0 / 60);
            var at = Place(app, person);
            // The feet of a capsule stand beside the point under its middle where the ground is steep.
            Assert.InRange(at.Y - 0.9f - hills.HeightAt(at.X, at.Z), -0.05f, 0.12f);
            Assert.Equal(CharacterGroundState.OnGround, app.World.Get<CharacterState>(person).GroundState);
            highest = MathF.Max(highest, at.Y);
        }
        Assert.True(highest > 5.5f && Place(app, person).X > 25f);
    }

    [Fact]
    public async Task WhatFallsOnTheGroundTouchesItOnce()
    {
        var met = new List<CollisionStarted>();
        await using var app = await StartAsync(new PluginDefinition("test.met", register:
        [
            SystemDefinition.Define("test.met", on: CoreSchedules.Last, run: (MessageReader<CollisionStarted> started) => { foreach (var one in started) met.Add(one); }),
        ]));
        var ground = Ground(app, new TerrainField(64));
        var crate = app.World.Spawn(new Transform(new Vector3(0.3f, 2f, 0.4f)), new RigidBody { Kind = RigidBodyKind.Dynamic }, new Collider { HalfExtents = new(1.6f, 0.3f, 1.6f), Flags = ColliderFlags.Events });
        Run(app, 3f);
        var only = Assert.Single(met);
        Assert.Equal([ground, crate], new[] { only.A, only.B }.OrderBy(static entity => entity.Raw));
    }

    // A sleeping body does not look at what is under it.
    [Fact]
    public async Task WhatLiesOnTheGroundFallsWhenThatIsDugAway()
    {
        await using var app = await StartAsync();
        Ground(app, new TerrainField(64));
        var crate = app.World.Spawn(new Transform(new Vector3(0f, 0.5f, 0f)), new RigidBody { Kind = RigidBodyKind.Dynamic }, new Collider { HalfExtents = new(0.5f) });
        Run(app, 4f);
        Assert.Equal(0.5f, Place(app, crate).Y, 0.03f);
        app.Assets.Replace("icicle.terrain:#hills", new TerrainField(64).Raise(Vector2.Zero, 20f, -3f));
        Run(app, 4f);
        Assert.Equal(-2.5f, Place(app, crate).Y, 0.1f);
    }

    [Fact]
    public async Task ATreeStopsWhoeverWalksIntoIt()
    {
        await using var app = await StartAsync(PlantsPlugin.Instance);
        var ground = Ground(app, new TerrainField(64));
        var tree = new PlantKind { Name = "Trees", Shape = PlantShape.Tree, PerSquareMeter = 0.05f, Trunk = new(0.2f, 3f) };
        app.World.Set(ground, new Plants { Paint = app.Assets.Create("icicle.plants:#one", new PlantField(64, [tree]).Paint(0, Vector2.Zero, 12f, 1f)) });
        Run(app, 0.2f);
        var trunk = Query<Transform, PlantTrunk>.In(app.World).TryFirst(out var stands, out _) ? stands.Translation : throw new InvalidOperationException("No tree grew.");
        var person = app.World.Spawn(new Transform(trunk + new Vector3(-1.5f, 0.92f, 0f)), new CharacterController { Radius = 0.3f }, new CharacterMove { Velocity = new(2f, 0f, 0f) });
        Run(app, 1f);
        Assert.InRange((Place(app, person) - trunk).X, -0.75f, -0.4f);
    }

    [Fact]
    public async Task ATreeThatAGameFelledStaysDownWhenItGoesBack()
    {
        await using var app = await StartAsync(PlantsPlugin.Instance);
        var tree = new PlantKind { Name = "Trees", Shape = PlantShape.Tree, PerSquareMeter = 0.05f, Trunk = new(0.2f, 3f) };
        app.World.Set(Ground(app, new TerrainField(64)), new Plants { Paint = app.Assets.Create("icicle.plants:#many", new PlantField(64, [tree]).Paint(0, Vector2.Zero, 30f, 1f)) });
        Run(app, 0.2f);
        List<Entity> Trees()
        {
            var trees = new List<Entity>();
            foreach (var (entity, _) in Query<PlantTrunk>.In(app.World)) trees.Add(entity);
            return trees;
        }
        var stood = Trees();
        Assert.True(stood.Count > 10);
        app.World.Despawn(stood[3]);
        Run(app, 0.1f);
        var left = Trees();
        Assert.Equal(stood.Count - 1, left.Count);

        var felled = app.Capture();
        Run(app, 0.1f);
        app.GoBack(felled);
        Run(app, 0.1f);
        Assert.Equal(left, Trees());
    }

    /// <summary>121 trees and their ground: the second World has no room for them, the third none for the new trees beside the old.</summary>
    [Theory]
    [InlineData(1000, null)]
    [InlineData(64, "58 Entities get none")]
    [InlineData(200, null)]
    public async Task AForestThatHasNoRoomInPhysicsSaysSoOnceAndOneThatMovesHasIt(int maxBodies, string? said)
    {
        await using var app = await StartAsync(maxBodies, PlantsPlugin.Instance);
        var tree = new PlantKind { Name = "Trees", Shape = PlantShape.Tree, PerSquareMeter = 0.03f, Trunk = new(0.2f, 3f) };
        var paint = new PlantField(64, [tree]);
        for (var i = 0; i < 4; i++) paint = paint.Paint(0, Vector2.Zero, 200f, 1f);
        var ground = Ground(app, new TerrainField(64));
        app.World.Set(ground, new Plants { Paint = app.Assets.Create("icicle.plants:#many", paint) });
        string[] Said() => [.. app.Log.Read(0, LogLevel.Warn).Records.Select(static record => record.Message)];
        Run(app, 0.1f);
        Assert.Equal(121, Query<PlantTrunk>.In(app.World).Count());
        Assert.Equal(said is null ? 0 : 1, Said().Length);
        if (said is not null) Assert.Contains(said, Said()[0]);

        for (var i = 1; i < 4; i++)
        {
            app.World.Set(ground, new Transform(new Vector3(i, 0f, 0f)));
            app.Step(1.0 / 60);
        }
        if (said is null) Assert.Empty(Said());
        else Assert.InRange(Said().Length, 1, 4);
    }

    private sealed class LateFiles(Task<byte[]> file) : IAssetSource
    {
        public string Id => "test.late";
        public string Prefix => "late/";
        public Task<byte[]> ReadAsync(string relativePath, CancellationToken cancellationToken = default) => file;
    }

    // Else a game would begin with everybody falling through a world that is still on its way.
    [Fact]
    public async Task NothingMovesUntilTheGroundIsThere()
    {
        var file = new TaskCompletionSource<byte[]>();
        await using var app = await StartAsync(new PluginDefinition("test.files", register: [new LateFiles(file.Task)]));
        Ground(app, app.Assets.Load("icicle.terrain:late/Hills.terrain"));
        var ball = Ball(app, new(0f, 0.6f, 0f));
        var person = app.World.Spawn(new Transform(new Vector3(3f, 1f, 0f)), new CharacterController(), new CharacterMove());
        app.World.Set(ball, new ExternalForce { Force = new(50f, 0f, 0f) });
        Run(app, 2f);
        Assert.Equal((new(0f, 0.6f, 0f), new(3f, 1f, 0f)), (Place(app, ball), Place(app, person)));

        app.World.Remove<ExternalForce>(ball);
        file.SetResult(Encoding.UTF8.GetBytes(TomlCodec.Emit(new TerrainField(64).ToJson())));
        await app.Assets.SettledAsync();
        Run(app, 2f);
        Assert.Equal(new Vector3(0f, 0.5f, 0f), Place(app, ball), (a, b) => (a - b).Length() < 0.03f);
        Assert.Equal(0.9f, Place(app, person).Y, 0.05f);
    }

    [Fact]
    public async Task TheOldGroundHoldsWhileAnotherIsOnItsWayAlsoWhenTheGameGoesBack()
    {
        var file = new TaskCompletionSource<byte[]>();
        await using var app = await StartAsync(new PluginDefinition("test.files", register: [new LateFiles(file.Task)]));
        var ground = Ground(app, new TerrainField(64));
        var ball = Ball(app, new(0f, 3f, 0f));
        Run(app, 0.1f);
        app.World.Set(ground, new Terrain { Heights = app.Assets.Load("icicle.terrain:late/Hills.terrain") });
        Run(app, 0.1f);
        var before = app.Capture();
        Run(app, 0.3f);
        var fell = Place(app, ball);
        Assert.True(fell.Y < 2.5f);
        app.GoBack(before);
        Run(app, 0.3f);
        Assert.Equal(fell, Place(app, ball));
        Run(app, 2f);
        Assert.Equal(0.5f, Place(app, ball).Y, 0.03f);
    }

    [Fact]
    public async Task TheTreesStandOnTheOldGroundWhileAnotherIsOnItsWay()
    {
        var file = new TaskCompletionSource<byte[]>();
        await using var app = await StartAsync(PlantsPlugin.Instance, new PluginDefinition("test.files", register: [new LateFiles(file.Task)]));
        var ground = Ground(app, new TerrainField(64));
        var tree = new PlantKind { Name = "Trees", Shape = PlantShape.Tree, PerSquareMeter = 0.05f, Trunk = new(0.2f, 3f) };
        app.World.Insert(ground, new Plants { Paint = app.Assets.Create("icicle.plants:#trees", new PlantField(64, [tree]).Paint(0, Vector2.Zero, 100f, 1f).Paint(0, Vector2.Zero, 100f, 1f)) });
        Run(app, 0.1f);
        Entity[] Trees()
        {
            var trees = new List<Entity>();
            foreach (var (entity, _) in Query<PlantTrunk>.In(app.World)) trees.Add(entity);
            return [.. trees];
        }
        app.World.Despawn(Trees()[0]);
        var left = Trees();
        Assert.True(left.Length > 20);

        app.World.Set(ground, new Terrain { Heights = app.Assets.Load("icicle.terrain:late/Hills.terrain") });
        Run(app, 0.1f);
        Assert.Equal(left, Trees());

        // Another hill in one corner: nobody has touched the trees of the others, nor the felled one.
        file.SetResult(Encoding.UTF8.GetBytes(TomlCodec.Emit(new TerrainField(64).Raise(new(20f, 20f), 8f, 3f).ToJson())));
        await app.Assets.SettledAsync();
        Run(app, 0.1f);
        Assert.InRange(Trees().Intersect(left).Count(), left.Length / 2, left.Length - 1);
        Assert.Equal(left.Length, Trees().Length);
    }

    [Fact]
    public async Task GroundThatCannotBeReadStopsNothing()
    {
        await using var app = await StartAsync(new PluginDefinition("test.files", register: [new LateFiles(Task.FromResult("nonsense"u8.ToArray()))]));
        Ground(app, app.Assets.Load("icicle.terrain:late/Hills.terrain"));
        await app.Assets.SettledAsync();
        var ball = Ball(app, new(0f, 0.6f, 0f));
        Run(app, 1f);
        Assert.True(Place(app, ball).Y < -2f);
    }

    // Makes the same bodies in the WebAssembly module that browsers get, and hashes where they are after every step.
    private const string Replay = """
        const [, wasm, steps] = process.argv;
        const { readFileSync } = await import("node:fs");
        const { createHash } = await import("node:crypto");
        const { instance } = await WebAssembly.instantiate(readFileSync(wasm), {
          env: { emscripten_notify_memory_growth() {} }, wasi_snapshot_preview1: { clock_time_get: () => 0 },
        });
        const x = instance.exports;
        x._initialize?.();
        const put = (bytes) => { const at = x.ij_alloc(bytes.length); new Uint8Array(x.memory.buffer, at, bytes.length).set(bytes); return at; };
        const world = x.ij_world_create(1024, 4096, 1024, 0, 8, 2);
        const { bodies, heights } = JSON.parse(readFileSync(0, "utf8"));
        const ground = Buffer.from(heights, "base64");
        for (const [i, given] of bodies.entries()) {
          const made = x.ij_body_create(world, put(Buffer.from(given, "base64")), i ? 0 : put(ground), i ? 0 : ground.length / 4);
          if (made === -1) throw new Error(`body ${i} was refused`);
        }
        const hash = createHash("sha256"), states = x.ij_alloc(80 * 64);
        for (let i = 0; i < Number(steps); i++) {
          x.ij_world_step(world, Math.fround(1 / 60), 1);
          const count = x.ij_world_copy_all_states(world, states, 64);
          hash.update(new Uint8Array(x.memory.buffer, states, count * 80));
        }
        console.log(hash.digest("hex"));
        """;

    [Fact]
    public void BodiesRollOverTheGroundTheSameInABrowser()
    {
        const int Steps = 600;
        var heights = Hills.ToHeights();
        var bodies = new List<IjBodyDesc> { Desc(ColliderShapeKind.HeightField, default) };
        for (var i = 0; i < 40; i++)
            bodies.Add(Desc((ColliderShapeKind)(i % 4), new(i % 8 * 3f - 10f, 8f + i % 3, i / 8 * 4f - 8f)));

        var jolt = NativeJoltBridge.Shared;
        var world = jolt.WorldCreate(1024, 4096, 1024, 0, 8, 2);
        foreach (var body in bodies)
        {
            var isGround = body.ShapeKind == (uint)ColliderShapeKind.HeightField;
            Assert.NotEqual(JoltAbi.InvalidHandle, jolt.BodyCreate(world, body, isGround ? heights : default, isGround ? (uint)heights.Length : 0));
        }
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var states = new IjBodyState[64];
        for (var i = 0; i < Steps; i++)
        {
            jolt.WorldStep(world, 1f / 60f, 1);
            hash.AppendData(MemoryMarshal.AsBytes(states.AsSpan(0, (int)jolt.WorldCopyAllStates(world, states))));
        }
        jolt.WorldDestroy(world);

        var wasm = Path.Combine(TestBytes.FindRepoRoot(), "Native", "Wasm", "icicle-jolt.wasm");
        using var node = Process.Start(new ProcessStartInfo("node", ["--input-type=module", "-e", Replay, wasm, $"{Steps}"])
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        })!;
        node.StandardInput.Write(new JsonObject
        {
            ["bodies"] = new JsonArray([.. bodies.Select(static body => (JsonNode)Convert.ToBase64String(MemoryMarshal.AsBytes([body])))]),
            ["heights"] = Convert.ToBase64String(MemoryMarshal.AsBytes<float>(heights)),
        }.ToJsonString());
        node.StandardInput.Close();
        var inBrowser = node.StandardOutput.ReadToEnd().Trim();
        Assert.True(inBrowser.Length == 64, node.StandardError.ReadToEnd());
        Assert.Equal(Convert.ToHexStringLower(hash.GetHashAndReset()), inBrowser);

        static IjBodyDesc Desc(ColliderShapeKind shape, Vector3 at) => new()
        {
            EntityRaw = (ulong)(at.X * 100f + at.Z * 10_000f + 1e6f), Kind = shape == ColliderShapeKind.HeightField ? 0u : 1u, BodyFlags = 1u, LayerMembership = 1u, LayerFilter = PhysicsConstants.AllLayers,
            ShapeKind = (uint)shape, Friction = 0.6f, Density = 1000f, PositionX = at.X, PositionY = at.Y, PositionZ = at.Z, RotationW = 1f,
            HalfExtentsX = 0.4f, HalfExtentsY = 0.3f, HalfExtentsZ = 0.5f, Radius = 0.4f, HalfHeight = 0.3f, Dynamic = new() { GravityScale = 1f, LinearDamping = 0.05f, AngularDamping = 0.05f },
        };
    }
}
