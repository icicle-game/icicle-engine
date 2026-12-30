using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Physics.Jolt;
using Icicle.Physics.Nav;

namespace Icicle.Physics.Tests;

public sealed class PhysicsRpcAndNavPluginTests
{
    private static async Task<(App App, ProtocolClient Client)> StartRpcAppAsync(
        AppMode mode = AppMode.Play,
        bool withPhysics = true,
        bool withNav = true)
    {
        var plugins = new List<PluginRef>
        {
            TransformPlugin.Instance,
            VolumePlugin.Instance,
            InspectionPlugin.Instance,
        };
        if (withPhysics) plugins.Add(JoltPhysicsPlugin.Instance);
        if (withNav) plugins.Add(NavPlugin.Instance);

        var app = App.Create(new AppOptions(
            Plugins: plugins,
            Mode: mode,
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        return (app, client);
    }

    private static float[] Vec3(float x, float y, float z) => [x, y, z];

    [Fact]
    public void PhysicsQuerySchemasAcceptHighGenerationEntities()
    {
        var hits = JsonNode.Parse("""{"hits":[{"entity":"9007199254740993","distance":1,"point":[0,0,0],"normal":[0,1,0]}]}""");
        var overlap = JsonNode.Parse("""{"entities":[0,"9007199254740993"]}""");
        Assert.Null(JsonSchemaValidator.Validate(hits, PhysicsMethods.Raycast.ResultSchema));
        Assert.Null(JsonSchemaValidator.Validate(overlap, PhysicsMethods.Overlap.ResultSchema));
    }

    [Fact]
    public async Task PhysicsRpcs_RaycastShapeCastOverlapPointBodyBodiesStatsDiscover_EndToEnd()
    {
        var (app, client) = await StartRpcAppAsync();
        await using var _ = app;
        var w = app.World;

        var floor = w.Spawn(
            CoreComponents.SceneId.Init("floor"),
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(10f, 0.5f, 10f))));

        var crate = w.Spawn(
            CoreComponents.SceneId.Init("crate"),
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "dynamic"), ("mass", 4f)),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 0.5f, 0.5f))));

        var bare = w.Spawn(CoreComponents.SceneId.Init("bare"));

        app.Step(1.0 / 60.0);

        // physics.discover
        var disc = (JsonObject)(await client.CallAsync("physics.discover"))!;
        Assert.Equal("icicle.physics.jolt", disc["backend"]!.GetValue<string>());
        Assert.Equal(PhysicsContracts.BackendContractId, disc["contract"]!.GetValue<string>());
        Assert.Equal("singlethread", disc["build"]!.GetValue<string>());
        var methods = ((JsonArray)disc["methods"]!).Select(static n => n!.GetValue<string>()).ToArray();
        Assert.Contains("physics.raycast", methods);
        Assert.Contains("physics.overlap", methods);
        Assert.Contains("physics.bodies", methods);
        Assert.Contains("physics.stats", methods);
        Assert.Contains("physics.discover", methods);

        // physics.raycast (downward hits crate first; all=true hits crate then floor)
        var rayOne = (JsonObject)(await client.CallAsync("physics.raycast", new JsonObject
        {
            ["origin"] = new JsonArray(0, 5, 0),
            ["direction"] = new JsonArray(0, -1, 0),
            ["maxDistance"] = 20,
        }))!;
        var oneHits = (JsonArray)rayOne["hits"]!;
        Assert.Single(oneHits);
        Assert.Equal(crate.Raw, oneHits[0]!["entity"]!.GetValue<ulong>());

        var rayAll = (JsonObject)(await client.CallAsync("physics.raycast", new JsonObject
        {
            ["origin"] = new JsonArray(0, 5, 0),
            ["direction"] = new JsonArray(0, -1, 0),
            ["maxDistance"] = 20,
            ["all"] = true,
        }))!;
        var allHits = (JsonArray)rayAll["hits"]!;
        Assert.Equal(2, allHits.Count);
        Assert.Equal(crate.Raw, allHits[0]!["entity"]!.GetValue<ulong>());
        Assert.Equal(floor.Raw, allHits[1]!["entity"]!.GetValue<ulong>());

        // Exclude by SceneId ("crate") hits floor directly.
        var rayEx = (JsonObject)(await client.CallAsync("physics.raycast", new JsonObject
        {
            ["origin"] = new JsonArray(0, 5, 0),
            ["direction"] = new JsonArray(0, -1, 0),
            ["maxDistance"] = 20,
            ["exclude"] = new JsonArray("crate"),
        }))!;
        Assert.Equal(floor.Raw, ((JsonArray)rayEx["hits"]!)[0]!["entity"]!.GetValue<ulong>());

        // physics.shape_cast
        var castRes = (JsonObject)(await client.CallAsync("physics.shape_cast", new JsonObject
        {
            ["shape"] = new JsonObject { ["shape"] = "sphere", ["radius"] = 0.25 },
            ["pose"] = new JsonObject { ["translation"] = new JsonArray(0, 5, 0) },
            ["direction"] = new JsonArray(0, -1, 0),
            ["maxDistance"] = 20,
        }))!;
        Assert.Equal(crate.Raw, ((JsonArray)castRes["hits"]!)[0]!["entity"]!.GetValue<ulong>());

        // physics.overlap & physics.point_query
        var ov = (JsonObject)(await client.CallAsync("physics.overlap", new JsonObject
        {
            ["shape"] = new JsonObject { ["shape"] = "sphere", ["radius"] = 0.4 },
            ["pose"] = new JsonObject { ["translation"] = new JsonArray(0, 0.5, 0) },
        }))!;
        Assert.Equal([crate.Raw], ((JsonArray)ov["entities"]!).Select(static n => n!.GetValue<ulong>()).ToArray());

        var pq = (JsonObject)(await client.CallAsync("physics.point_query", new JsonObject
        {
            ["point"] = new JsonArray(0, 0.5, 0),
        }))!;
        Assert.Equal([crate.Raw], ((JsonArray)pq["entities"]!).Select(static n => n!.GetValue<ulong>()).ToArray());

        // physics.body by SceneId + bad_state on entity without body
        var bodyRes = (JsonObject)(await client.CallAsync("physics.body", new JsonObject { ["entity"] = "crate" }))!;
        Assert.Equal(crate.Raw, bodyRes["entity"]!.GetValue<ulong>());
        Assert.Equal(4.0, bodyRes["mass"]!.GetValue<double>(), precision: 3);

        var bareErr = await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("physics.body", new JsonObject { ["entity"] = bare.Raw }));
        Assert.Equal(IcicleErrorCodes.BadState, bareErr.Code);

        // physics.bodies returns sorted list of both bodies
        var bodiesRes = (JsonObject)(await client.CallAsync("physics.bodies"))!;
        var bodyList = (JsonArray)bodiesRes["bodies"]!;
        Assert.Equal(2, bodyList.Count);
        Assert.Equal(floor.Raw, bodyList[0]!["entity"]!.GetValue<ulong>());
        Assert.Equal(crate.Raw, bodyList[1]!["entity"]!.GetValue<ulong>());

        // physics.stats
        var stats = (JsonObject)(await client.CallAsync("physics.stats"))!;
        Assert.Equal(2, stats["bodies"]!.GetValue<int>());
        Assert.Equal("singlethread", stats["build"]!.GetValue<string>());

        // Validation: degenerate 2D polygon rejected with icicle.invalid_params at shape.vertices
        var polyErr = await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("physics.overlap", new JsonObject
            {
                ["dim"] = "2d",
                ["shape"] = new JsonObject
                {
                    ["shape"] = "polygon",
                    ["vertices"] = new JsonArray(new JsonArray(0, 0), new JsonArray(1, 0), new JsonArray(2, 0)),
                },
                ["pose"] = new JsonObject { ["translation"] = new JsonArray(0, 0) },
            }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, polyErr.Code);
        Assert.Equal("shape.vertices", polyErr.Path);
    }

    [Fact]
    public async Task PhysicsRpcs_RejectEditModeWithBadState()
    {
        var (app, client) = await StartRpcAppAsync(mode: AppMode.Edit);
        await using var _ = app;

        var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("physics.stats"));
        Assert.Equal(IcicleErrorCodes.BadState, err.Code);
    }

    [Fact]
    public async Task NavPlugin_WithBoundsAndModifierVolumes_BakesSteersAgentAndServesNavRpcs()
    {
        var (app, client) = await StartRpcAppAsync();
        await using var _ = app;
        var w = app.World;

        // Wide static floor [-20, 20] x [-20, 20], top at y = 0.
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(20f, 0.5f, 20f))));

        // Restrict baking via NavBoundsVolume to [-5, 5] x [-5, 5].
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(5f, 2f, 5f))),
            PhysicsComponents.NavBoundsVolume.Init());

        // NavModifierVolume exclude + higher-priority include check.
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(1f, 2f, 1f)), ("priority", 1)),
            PhysicsComponents.NavModifierVolume.Init(("mode", "exclude")));

        // Stats before bake.
        var statsBefore = (JsonObject)(await client.CallAsync("nav.stats"))!;
        Assert.False(statsBefore["baked"]!.GetValue<bool>());

        // Bake via nav.bake RPC.
        var baked = (JsonObject)(await client.CallAsync("nav.bake", new JsonObject
        {
            ["cellSize"] = 0.5,
            ["agentRadius"] = 0.25,
        }))!;
        Assert.True(baked["polygons"]!.GetValue<int>() >= 1);

        // Verify NavBoundsVolume clipped all baked polygons within [-5.5, 5.5] (not [-20, 20]!).
        var polysRes = (JsonObject)(await client.CallAsync("nav.polygons"))!;
        var polys = (JsonArray)polysRes["polygons"]!;
        Assert.NotEmpty(polys);
        foreach (var p in polys)
        {
            var po = (JsonObject)p!;
            Assert.True(po["minX"]!.GetValue<double>() >= -5.6);
            Assert.True(po["maxX"]!.GetValue<double>() <= 5.6);
            Assert.True(po["minZ"]!.GetValue<double>() >= -5.6);
            Assert.True(po["maxZ"]!.GetValue<double>() <= 5.6);
        }

        // nav.nearest_point
        var nearest = (JsonObject)(await client.CallAsync("nav.nearest_point", new JsonObject
        {
            ["point"] = new JsonArray(12, 3, 0),
        }))!;
        Assert.True(nearest["found"]!.GetValue<bool>());
        var np = (JsonArray)nearest["point"]!;
        Assert.True(np[0]!.GetValue<double>() <= 5.6);

        // nav.find_path
        var pathRes = (JsonObject)(await client.CallAsync("nav.find_path", new JsonObject
        {
            ["start"] = new JsonArray(-3, 0, 0),
            ["goal"] = new JsonArray(3, 0, 0),
        }))!;
        var pts = (JsonArray)pathRes["points"]!;
        Assert.True(pts.Count >= 2);

        // NavAgent steers to goal and arrives.
        var agent = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-3f, 0f, 0f))),
            NavComponents.NavAgent.Init(
                ("target", Vec3(3f, 0f, 0f)),
                ("speed", 6f),
                ("stoppingDistance", 0.35f),
                ("active", 1u)));

        for (var i = 0; i < 90; i++) app.Step(1.0 / 60.0);

        var st = w.Get(agent, NavComponents.NavAgentState)!;
        Assert.Equal("arrived", (string)st["status"]!);
        var agentPos = (float[])w.Get(agent, CoreComponents.Transform)!["translation"]!;
        Assert.InRange(agentPos[0], 2.5f, 3.5f);

        // nav.clear
        var cleared = (JsonObject)(await client.CallAsync("nav.clear"))!;
        Assert.True(cleared["cleared"]!.GetValue<bool>());
        var statsAfter = (JsonObject)(await client.CallAsync("nav.stats"))!;
        Assert.False(statsAfter["baked"]!.GetValue<bool>());
    }

    [Fact]
    public async Task NavPlugin_WorksStandaloneWithoutPhysicsPlugin()
    {
        var (app, client) = await StartRpcAppAsync(withPhysics: false, withNav: true);
        await using var _ = app;
        app.Step(1.0 / 60.0);
        var stats = (JsonObject)(await client.CallAsync("nav.stats"))!;
        Assert.False(stats["baked"]!.GetValue<bool>());
    }

    [Fact]
    public async Task NavModifierVolume_ExcludeAndHigherPriorityIncludeOverride()
    {
        var (app, _) = await StartRpcAppAsync();
        await using var _ = app;
        var w = app.World;

        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(2f, 0.5f, 2f))));

        // Low-priority exclude covers the entire platform -> 0 walkable polygons.
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(4f, 2f, 4f)), ("priority", 1)),
            PhysicsComponents.NavModifierVolume.Init(("mode", "exclude")));

        var excludedMesh = NavPlugin.BakeFromWorld(w, new NavBakeParams(CellSize: 0.5f, AgentRadius: 0.25f));
        Assert.Empty(excludedMesh.Polys);

        // Higher-priority include overrides the exclude -> platform becomes walkable again.
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 0f, 0f))),
            VolumeComponents.Volume.Init(("shape", "box"), ("halfExtents", Vec3(4f, 2f, 4f)), ("priority", 5)),
            PhysicsComponents.NavModifierVolume.Init(("mode", "include")));

        var includedMesh = NavPlugin.BakeFromWorld(w, new NavBakeParams(CellSize: 0.5f, AgentRadius: 0.25f));
        Assert.NotEmpty(includedMesh.Polys);
    }
    private static NavMeshStore BakeFloor(World w)
    {
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, -0.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(10f, 0.5f, 10f))));
        NavPlugin.BakeFromWorld(w, new NavBakeParams(CellSize: 0.5f, AgentRadius: 0.25f));
        return w.GetObjectResource<NavMeshStore>(NavResources.NavMeshResource)!;
    }

    [Fact]
    public async Task CharacterNavAgent_TowardFixedTarget_SearchesPathOnce()
    {
        var (app, _) = await StartRpcAppAsync();
        await using var _ = app;
        var w = app.World;
        var store = BakeFloor(w);

        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-6f, 0.95f, 0f))),
            PhysicsComponents.CharacterController.Init(("radius", 0.35f), ("halfHeight", 0.55f)),
            PhysicsComponents.CharacterMove.Init(),
            NavComponents.NavAgent.Init(
                ("target", Vec3(6f, 0f, 0f)),
                ("speed", 4f),
                ("active", 1u)));

        for (var i = 0; i < 30; i++) app.Step(1.0 / 60.0);

        Assert.Equal(1, store.PathSearches);
    }

    [Theory]
    [InlineData(7f)]
    [InlineData(9f)]
    [InlineData(10f)]
    public async Task FastCharacterNavAgent_RoundsCornersOfACachedPath_AndArrives(float speed)
    {
        var (app, _) = await StartRpcAppAsync();
        await using var _ = app;
        var w = app.World;
        w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(0f, 1.5f, 0f))),
            PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec3(0.5f, 1.5f, 3f))));
        var store = BakeFloor(w);

        var agent = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-6f, 0.95f, 0.3f))),
            PhysicsComponents.CharacterController.Init(("radius", 0.35f), ("halfHeight", 0.55f)),
            PhysicsComponents.CharacterMove.Init(),
            NavComponents.NavAgent.Init(
                ("target", Vec3(6f, 0f, 0.3f)),
                ("speed", speed),
                ("active", 1u)));

        for (var i = 0; i < 600; i++) app.Step(1.0 / 60.0);

        var pos = (float[])w.Get(agent, CoreComponents.Transform)!["translation"]!;
        Assert.True((string)w.Get(agent, NavComponents.NavAgentState)!["status"]! == "arrived",
            $"Agent at speed {speed} stuck at ({pos[0]}, {pos[2]}).");
        Assert.Equal(1, store.PathSearches);
    }

    [Theory]
    [InlineData(NavAgentStatus.Idle)]
    [InlineData(NavAgentStatus.Unreachable)]
    public async Task ACharacterStopsOnceWhenItsAgentGivesUpAndThenBelongsToTheGame(NavAgentStatus status)
    {
        var (app, _) = await StartRpcAppAsync();
        await using var _ = app;
        var w = app.World;
        var store = BakeFloor(w);
        var agent = w.Spawn(
            new Transform(new(-6f, 0.95f, 0f)),
            new CharacterController { Radius = 0.35f, HalfHeight = 0.55f },
            new NavAgent { Target = new(6f, 0f, 0f), Active = true });
        for (var i = 0; i < 10; i++) app.Step(1.0 / 60.0);
        Assert.Equal(4f, w.Get<CharacterMove>(agent).Velocity.X, 3);

        if (status == NavAgentStatus.Idle) w.Set(agent, w.Get<NavAgent>(agent) with { Active = false });
        else store.Mesh = null;
        app.Step(1.0 / 60.0);
        Assert.Equal(status, w.Get<NavAgentState>(agent).Status);
        Assert.Equal(default, w.Get<CharacterMove>(agent).Velocity);

        w.Set(agent, w.Get<CharacterMove>(agent) with { Velocity = new(0f, 0f, 2f) });
        for (var i = 0; i < 10; i++) app.Step(1.0 / 60.0);
        Assert.Equal(new(0f, 0f, 2f), w.Get<CharacterMove>(agent).Velocity);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAgentArrivesAtThePlaceOnTheNavMeshThatIsNearestToATargetOffIt(bool character)
    {
        var (app, _) = await StartRpcAppAsync();
        await using var _ = app;
        var w = app.World;
        var store = BakeFloor(w);
        var agent = w.Spawn(new Transform(new(6f, character ? 0.95f : 0f, 0f)), new NavAgent { Target = new(15f, 0f, 0f), Active = true });
        if (character) w.Set(agent, new CharacterController { Radius = 0.35f, HalfHeight = 0.55f });

        for (var i = 0; i < 120; i++) app.Step(1.0 / 60.0);

        // The floor ends at 10, and the mesh a cell or less before that.
        Assert.InRange(w.Get<Transform>(agent).Translation.X, 9f, 10f);
        var state = w.Get<NavAgentState>(agent);
        Assert.Equal(NavAgentStatus.Arrived, state.Status);
        Assert.InRange(state.RemainingDistance, 0f, 0.25f);
        if (character) Assert.Equal(default, w.Get<CharacterMove>(agent).Velocity);
        Assert.Equal(1, store.PathSearches);
    }

    [Fact]
    public async Task DespawnedMovingNavAgents_LeaveNoCachedPaths()
    {
        var (app, _) = await StartRpcAppAsync();
        await using var _ = app;
        var w = app.World;
        var store = BakeFloor(w);

        var agents = new List<Entity>();
        for (var i = 0; i < 50; i++)
        {
            agents.Add(w.Spawn(
                CoreComponents.Transform.Init(("translation", Vec3(-6f, 0f, -5f + i * 0.2f))),
                NavComponents.NavAgent.Init(("target", Vec3(6f, 0f, 0f)), ("active", 1u))));
        }
        var keeper = w.Spawn(
            CoreComponents.Transform.Init(("translation", Vec3(-6f, 0f, 5f))),
            NavComponents.NavAgent.Init(("target", Vec3(6f, 0f, 5f)), ("active", 1u)));
        app.Step(1.0 / 60.0);
        Assert.Equal(51, store.PathCache.Count);

        foreach (var e in agents) w.Despawn(e);
        app.Step(1.0 / 60.0);
        Assert.Equal([keeper], store.PathCache.Keys);

        w.Despawn(keeper);
        app.Step(1.0 / 60.0);
        Assert.Empty(store.PathCache);
    }
    [Fact]
    public async Task PhysicsOverlap_LargeConvexHull_ValidatesInLinearTime()
    {
        var (app, client) = await StartRpcAppAsync();
        await using var _ = app;
        app.Step(1.0 / 60.0);

        JsonObject Overlap(bool withApex)
        {
            var verts = new JsonArray();
            for (var x = 0; x < 45; x++)
            {
                for (var z = 0; z < 45; z++) verts.Add((JsonNode)new JsonArray(x * 0.1, 0, z * 0.1));
            }
            if (withApex) verts.Add((JsonNode)new JsonArray(2, 1, 2));
            return new JsonObject
            {
                ["shape"] = new JsonObject { ["shape"] = "convexHull", ["vertices"] = verts },
                ["pose"] = new JsonObject { ["translation"] = new JsonArray(0, 0, 0) },
            };
        }

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("physics.overlap", Overlap(withApex: false)));
        Assert.Equal(IcicleErrorCodes.InvalidParams, err.Code);
        Assert.Equal("shape.vertices", err.Path);

        var ok = (JsonObject)(await client.CallAsync("physics.overlap", Overlap(withApex: true)))!;
        Assert.Empty((JsonArray)ok["entities"]!);
        Assert.True(sw.ElapsedMilliseconds < 1000, $"Expected hull validation to stay linear, took {sw.ElapsedMilliseconds} ms.");
    }

    [Fact]
    public async Task PhysicsOverlap_LargePolygon2D_ValidatesInLinearTime()
    {
        var (app, client) = await StartRpcAppAsync();
        await using var _ = app;
        app.Step(1.0 / 60.0);

        JsonObject Overlap(bool withApex)
        {
            var verts = new JsonArray();
            for (var x = 0; x < 40000; x++) verts.Add((JsonNode)new JsonArray(x * 0.001, 0));
            if (withApex) verts.Add((JsonNode)new JsonArray(30, 1));
            return new JsonObject
            {
                ["dim"] = "2d",
                ["shape"] = new JsonObject { ["shape"] = "polygon", ["vertices"] = verts },
                ["pose"] = new JsonObject { ["translation"] = new JsonArray(0, 0) },
            };
        }

        // Rejecting all-collinear vertices was the quadratic case.
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("physics.overlap", Overlap(withApex: false)));
        sw.Stop();
        Assert.Equal(IcicleErrorCodes.InvalidParams, err.Code);
        Assert.Equal("shape.vertices", err.Path);
        Assert.True(sw.ElapsedMilliseconds < 5000, $"Expected polygon validation to stay linear, took {sw.ElapsedMilliseconds} ms.");

        var ok = (JsonObject)(await client.CallAsync("physics.overlap", Overlap(withApex: true)))!;
        Assert.Empty((JsonArray)ok["entities"]!);
    }
}
