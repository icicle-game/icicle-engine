using System.Numerics;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Physics.Jolt;
using Icicle.Physics.Nav;

namespace Icicle.Physics.Tests;

/// <summary>What the <c>physics.*</c> and <c>nav.*</c> methods and the Jolt Plugin make of the values they are given.</summary>
public sealed class PhysicsParamsTests
{
    /// <summary>An App with a baked floor and a crate on it, Entity 1.</summary>
    private static async Task<App> NewAppAsync()
    {
        var app = App.Create(new AppOptions([TransformPlugin.Instance, VolumePlugin.Instance, InspectionPlugin.Instance, JoltPhysicsPlugin.Instance, NavPlugin.Instance],
            ExecutorMode: ExecutorMode.Single));
        await app.StartAsync();
        float[] Vec(float x, float y, float z) => [x, y, z];
        app.World.Spawn(CoreComponents.Transform.Init(("translation", Vec(0, -1, 0))), PhysicsComponents.RigidBody.Init(("kind", "static")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec(6, 1, 6))));
        app.World.Spawn(CoreComponents.Transform.Init(("translation", Vec(4, 1, 0))), PhysicsComponents.RigidBody.Init(("kind", "dynamic")),
            PhysicsComponents.Collider.Init(("shape", "box"), ("halfExtents", Vec(1, 1, 1))));
        app.Step(1.0 / 60.0);
        NavPlugin.BakeFromWorld(app.World);
        return app;
    }

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private static readonly Dictionary<string, JsonObject> Samples = new()
    {
        ["physics.raycast"] = Json("""{"origin":[0,1,0],"direction":[1,0,0],"maxDistance":20,"all":true,"mask":1,"exclude":[0]}"""),
        ["physics.shape_cast"] = Json("""{"shape":{"shape":"box","halfExtents":[1,1,1]},"pose":{"translation":[0,2,0],"rotation":[0,0,0,1]},"direction":[1,0,0],"maxDistance":20,"mask":1}"""),
        ["physics.overlap"] = Json("""{"shape":{"shape":"capsule","radius":1,"halfHeight":1},"pose":{"translation":[4,1,0]},"mask":1}"""),
        ["physics.point_query"] = Json("""{"point":[4,1,0],"mask":1}"""),
        ["physics.body"] = Json("""{"entity":1}"""),
        ["nav.bake"] = Json("""{"cellSize":1,"agentRadius":0,"agentHeight":2,"maxClimb":1,"maxSlopeAngle":1}"""),
        ["nav.find_path"] = Json("""{"start":[0,0,4],"goal":[4,0,4],"maxPoints":2}"""),
        ["nav.nearest_point"] = Json("""{"point":[4,0,4]}"""),
    };

    [Fact]
    public Task EveryMethodGivesOneAnswerForEveryFormOfANumber() => ParamForms.AssertOneAnswerAsync(NewAppAsync, Samples, "physics", "nav");

    [Theory]
    [InlineData("physics.raycast", """{"origin":[0,9],"direction":[0,-1,0],"maxDistance":20}""", "origin")]
    [InlineData("physics.raycast", """{"origin":[0,9,0],"direction":[0,-1,0],"maxDistance":1e300}""", "maxDistance")]
    [InlineData("physics.raycast", """{"origin":[0,9,0],"direction":[0,-1,0],"maxDistance":20,"mask":4294967296}""", "mask")]
    [InlineData("physics.overlap", """{"shape":{"shape":"polygon","vertices":[[0,0],[1,0,0],[0,1]]},"pose":{"translation":[0,0]},"dim":"2d"}""", "shape.vertices[1]")]
    [InlineData("physics.overlap", """{"shape":{"shape":"rect"},"pose":{"translation":[0,0]},"dim":"2d"}""", "shape.shape")]
    [InlineData("nav.find_path", """{"start":[0,0,4],"goal":[4,0,4],"maxPoints":65537}""", "maxPoints")]
    public async Task AValueAMethodCannotHoldIsRefusedByItsKey(string method, string parameters, string path)
    {
        await using var app = await NewAppAsync();
        var error = await Assert.ThrowsAsync<IcicleError>(() => new ProtocolClient(app.Inspection.CreateHandler()).CallAsync(method, Json(parameters)));
        Assert.Equal((IcicleErrorCodes.InvalidParams, path), (error.Code, error.Path));
    }

    [Fact]
    public async Task DiscoverShowsTheValueAParamHasWhenItIsLeftOut()
    {
        await using var app = await NewAppAsync();
        var methods = app.Inspection.Methods;
        string? Default(string method, string param) => methods[method].ParamsSchema["properties"]![param]!["default"]?.ToJsonString();
        Assert.Equal(("\"3d\"", "false", "4294967295"), (Default("physics.raycast", "dim"), Default("physics.raycast", "all"), Default("physics.raycast", "mask")));
        Assert.Equal(("0.25", "1.8", "512"), (Default("nav.bake", "cellSize"), Default("nav.bake", "agentHeight"), Default("nav.find_path", "maxPoints")));
    }

    [Theory]
    [InlineData("maxBodies", "0")]
    [InlineData("maxBodies", "8388609")]
    [InlineData("maxBodyPairs", "107374183")]
    [InlineData("maxContactConstraints", "8521761")]
    [InlineData("workerThreads", "5000000000")]
    [InlineData("substeps", "1.5")]
    [InlineData("workerThreads", "\"many\"")]
    [InlineData("interpolate", "1")]
    [InlineData("maxBodys", "8")]
    public void AConfigValueThatIsNoneRefusesTheApp(string key, string value)
    {
        var plugin = PluginRef.From(JoltPhysicsPlugin.Instance, new JsonObject { [key] = JsonNode.Parse(value) });
        var error = Assert.Throws<AppBuildError>(() => App.Create(new AppOptions([TransformPlugin.Instance, plugin])));
        Assert.Contains($"wrong: \"{key}\" ", error.Message);
    }

    [Theory]
    [InlineData(8_388_609, 16, 16)]
    [InlineData(16, 107_374_183, 16)]
    [InlineData(16, 16, 8_521_761)]
    public void AJoltWorldIsNotMadeSmallerThanItWasAskedFor(int bodies, int pairs, int constraints)
    {
        new JoltPhysicsWorld(new PhysicsWorldOptions(MaxBodies: 8_388_608)).Dispose();
        var error = Assert.Throws<InvalidOperationException>(() =>
            new JoltPhysicsWorld(new PhysicsWorldOptions(MaxBodies: bodies, MaxBodyPairs: pairs, MaxContactConstraints: constraints)).Dispose());
        Assert.Contains($"{bodies} bodies, {pairs} body pairs and {constraints} contact constraints", error.Message);
    }

    [Fact]
    public async Task TheHullOfASceneFileMayHaveWholeNumbersAndNamesAPointThatIsNone()
    {
        await using var app = await NewAppAsync();
        IReadOnlyList<Entity> Load(string points) => SceneCodec.LoadScene(app.World, SceneCodec.ParseRaw($"""
            format = "icicle.scene@1"
            [components]
            "icicle.ConvexHull" = 1
            [[entities]]
            id = "rock"
            [entities.components]
            "icicle.ConvexHull" = {points}
            """), SceneLoadMode.Replace);
        Assert.Equal([new Vector3(0, 1, 2)], app.World.GetObject<Vector3[]>(Load("[[0, 1, 2.0]]")[0], PhysicsComponents.ConvexHull)!);
        var error = Assert.Throws<SceneError>(() => Load("[[0, 1, 2], [3, 4]]"));
        Assert.Equal("entities[0].components.icicle.ConvexHull[1] must have 3 numbers", error.Message);
        Assert.Equal("entities[0].components.icicle.ConvexHull must be an array", Assert.Throws<SceneError>(() => Load("2")).Message);
    }
}
