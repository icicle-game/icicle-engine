using System.Text.Json.Nodes;
using Icicle.Core.Protocol;
using Xunit;

namespace Icicle.Core.Tests;

public sealed class WorldApplyTests
{
    [Fact]
    public async Task UndoRebuildsCyclesAcrossSeparateDespawnOperations()
    {
        var link = ComponentDefinition.Define("game.Link", ComponentSchema.Create(("to", FieldSchema.EntityRef)));
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [link]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var a = app.World.Spawn(CoreComponents.SceneId.Init("a"));
        var b = app.World.Spawn(CoreComponents.SceneId.Init("b"), link.Init(("to", a)));
        app.World.Insert(a, link.Init(("to", b)));
        var before = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();
        var result = await client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"despawn","entity":"a"},{"op":"despawn","entity":"b"}]
            """)!.AsArray());

        await client.ApplyWorldOpsAsync(result!["inverse"]!.AsArray());
        Assert.Equal(before, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task RepeatingDuplicateUndoAndRedoKeepsOneSubtreeAction()
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var root = app.World.Spawn(CoreComponents.SceneId.Init("root"));
        app.World.Spawn(CoreComponents.ChildOf.Init(("parent", root)));
        var after = app.World.Spawn();

        var result = await client.CallAsync("world.duplicate", new JsonObject { ["entity"] = "root" });
        for (var cycle = 0; cycle < 4; cycle++)
        {
            var undo = result!["inverse"]!.AsArray();
            Assert.Single(undo);
            var removed = await client.ApplyWorldOpsAsync(undo);
            Assert.Equal([root, after], app.World.Roots());
            result = await client.ApplyWorldOpsAsync(removed!["inverse"]!.AsArray());
            var roots = app.World.Roots();
            Assert.Equal(3, roots.Count);
            Assert.Equal(after, roots[2]);
            Assert.Single(app.World.Children(roots[1]));
        }
    }

    /// <summary>The tiles of a ground come some frames after it, and come again by themselves.</summary>
    [Fact]
    public async Task WhatIsGeneratedBelowAnEntityIsNoPartOfAnEditOfIt()
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        void Generate(Entity below) => app.World.Spawn(CoreComponents.ChildOf.Init(("parent", app.World.Spawn(SceneComponents.Generated.Init(), CoreComponents.ChildOf.Init(("parent", below))))));

        var result = await client.ApplyWorldOpsAsync(JsonNode.Parse("""[{"op":"spawn","components":{"icicle.SceneId":"ground"}}]""")!.AsArray());
        for (var cycle = 0; cycle < 3; cycle++)
        {
            Generate(Assert.Single(app.World.Roots()));
            result = await client.ApplyWorldOpsAsync(result!["inverse"]!.AsArray());
            Assert.Equal(0, app.World.AliveEntityCount);
            result = await client.ApplyWorldOpsAsync(result!["inverse"]!.AsArray());
            Assert.Equal(1, app.World.AliveEntityCount);
        }
        Generate(app.World.Roots()[0]);
        await client.CallAsync("world.duplicate", new JsonObject { ["entity"] = "ground" });
        Assert.Equal(4, app.World.AliveEntityCount);
    }

    [Fact]
    public async Task RemovingComponentsMindsWhatRequiresThem()
    {
        var lamp = ComponentDefinition.DefineTag("game.Lamp", requires: [CoreComponents.Transform]);
        await using var app = App.Create(new AppOptions(Plugins: [new PluginDefinition("game", requires: [InspectionPlugin.Instance, TransformPlugin.Instance], register: [lamp])]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var entity = app.World.Spawn(CoreComponents.SceneId.Init("lamp"), lamp.Init(), CoreComponents.Transform.Init(("translation", new float[] { 1, 2, 3 })));
        Task<JsonNode?> RemoveAsync(string components) => client.ApplyWorldOpsAsync([new JsonObject { ["op"] = "remove", ["entity"] = "lamp", ["components"] = JsonNode.Parse(components) }]);

        var error = await Assert.ThrowsAsync<IcicleError>(() => RemoveAsync("""["icicle.Transform"]"""));
        Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code);
        Assert.Contains("cannot remove \"icicle.Transform\" because \"game.Lamp\" requires it", error.Message, StringComparison.Ordinal);

        // Both at once, in either order.
        var removed = await RemoveAsync("""["icicle.Transform", "game.Lamp"]""");
        Assert.Equal((null, null), (app.World.Get(entity, lamp), app.World.Get(entity, CoreComponents.Transform)));
        await client.ApplyWorldOpsAsync(removed!["inverse"]!.AsArray());
        Assert.NotNull(app.World.Get(entity, lamp));
        Assert.Equal(new float[] { 1, 2, 3 }, app.World.Get(entity, CoreComponents.Transform)!["translation"]);
    }

    [Fact]
    public async Task UndoClearsNonParentReferencesThatAreNoLongerAlive()
    {
        var schema = ComponentSchema.Create(("to", FieldSchema.EntityRef));
        var link = ComponentDefinition.Define("game.Link", schema);
        var target = ResourceDefinition.Define("game.Target", schema);
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [link, target]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var world = app.World;
        var gone = world.Spawn();
        var a = world.Spawn(CoreComponents.SceneId.Init("a"), link.Init(("to", gone)));
        world.Spawn(CoreComponents.SceneId.Init("b"), link.Init(("to", gone)));
        world.InsertResource(target, ("to", gone));
        var result = await client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"mutate","entity":"a","components":{"game.Link":{"to":"a"}}},
             {"op":"set_resource","resource":"game.Target","value":{"to":"a"}},
             {"op":"despawn","entity":"b"}]
            """)!.AsArray());
        world.Despawn(gone);
        await client.ApplyWorldOpsAsync(result!["inverse"]!.AsArray());

        Assert.Equal(Entity.None, world.Get(a, link)!["to"]);
        Assert.Equal(Entity.None, world.Get(world.FindBySceneId("b")!.Value, link)!["to"]);
        Assert.Equal(Entity.None, world.GetResource(target)["to"]);
    }

    [Fact]
    public async Task KeepWorldTransformRejectsSingularParentWithoutMovingTheChild()
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        app.World.Spawn(CoreComponents.SceneId.Init("parent"), CoreComponents.Transform.Init(("scale", new float[] { 0, 1, 1 })));
        app.World.Spawn(CoreComponents.SceneId.Init("child"), CoreComponents.Transform.Init(("translation", new float[] { 5, 0, 0 })));
        var before = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();
        var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"reparent","entity":"child","parent":"parent","keepWorldTransform":true}]
            """)!.AsArray()));

        Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code);
        Assert.Equal(before, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task KeepWorldTransformRejectsAnInfiniteWorldMatrixWithoutMovingTheChild()
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        // 1e30 * 1e30 overflows float, so the child's world X axis is infinite while its determinant stays infinite too.
        var parent = app.World.Spawn(CoreComponents.SceneId.Init("parent"), CoreComponents.Transform.Init(("scale", new float[] { 1e30f, 1, 1 })));
        app.World.Spawn(
            CoreComponents.SceneId.Init("child"),
            CoreComponents.ChildOf.Init(("parent", parent)),
            CoreComponents.Transform.Init(("scale", new float[] { 1e30f, 1, 1 })));
        var before = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();
        var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"reparent","entity":"child","parent":null,"keepWorldTransform":true}]
            """)!.AsArray()));

        Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code);
        Assert.Contains("singular transform", error.Message);
        Assert.Equal(before, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task KeepWorldTransformRejectsAnInfiniteWorldTranslationWithoutMovingTheChild()
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        // The basis stays finite (X axis 1e30), but 1e30 * 1e30 overflows the child's world X translation.
        var parent = app.World.Spawn(CoreComponents.SceneId.Init("parent"), CoreComponents.Transform.Init(("scale", new float[] { 1e30f, 1, 1 })));
        app.World.Spawn(
            CoreComponents.SceneId.Init("child"),
            CoreComponents.ChildOf.Init(("parent", parent)),
            CoreComponents.Transform.Init(("translation", new float[] { 1e30f, 0, 0 })));
        var before = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();
        var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"reparent","entity":"child","parent":null,"keepWorldTransform":true}]
            """)!.AsArray()));

        Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code);
        Assert.Contains(".parent\" cannot preserve world transform under a singular transform", error.Message);
        Assert.Equal(before, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task FailedRollbackReportsBothErrorsInsteadOfTheOriginalOne()
    {
        var fragile = ResourceDefinition.DefineObject<string>(
            "game.Fragile",
            serializer: new ValueSerializer<string>(
                static s => JsonValue.Create(s),
                static j => j!.GetValue<string>() is "unloadable" ? throw new InvalidOperationException("cannot load it") : j.GetValue<string>()));
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [fragile]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        app.World.InsertObjectResource(fragile, "unloadable");

        var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"set_resource","resource":"game.Fragile","value":"loaded"},
             {"op":"set_resource","resource":"game.Missing","value":{}}]
            """)!.AsArray()));

        Assert.Equal(IcicleErrorCodes.BadState, error.Code);
        Assert.Contains("game.Missing", error.Message);
        Assert.Contains("cannot load it", error.Message);
    }

    [Fact]
    public async Task AnObjectValueItsSerializerRefusesIsNamedByItsPlace()
    {
        static ValueSerializer<string> Points() => new(
            static s => JsonNode.Parse(s),
            static j => new JsonFields(j!.AsObject()).FloatRows("points", 2).Length.ToString());
        var hull = ComponentDefinition.DefineObject<string>("game.Hull", serializer: Points());
        var path = ResourceDefinition.DefineObject<string>("game.Path", serializer: Points());
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [hull, path]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var target = app.World.Spawn(CoreComponents.SceneId.Init("target"));

        const string bad = """{"points":[[0,1],[2]]}""";
        async Task Op(string op, string place, string reason = "must have 2 numbers")
        {
            var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(JsonNode.Parse($"[{op}]")!.AsArray()));
            Assert.Equal((IcicleErrorCodes.InvalidParams, place, $"Invalid params: \"{place}\" {reason}."), (error.Code, error.Path, error.Message));
        }
        await Op($$$"""{"op":"insert","entity":"target","components":{"game.Hull":{{{bad}}}}}""", "ops[0].components.game.Hull.points[1]");
        await Op($$$"""{"op":"set_resource","resource":"game.Path","value":{{{bad}}}}""", "ops[0].value.points[1]");
        await Op("""{"op":"insert","entity":"target","components":{"icicle.SceneOverrides":{"removedEntities":1}}}""",
            "ops[0].components.icicle.SceneOverrides.removedEntities", "must be an array of relative Scene Ids");

        void Scene(string body, string place)
        {
            var error = Assert.Throws<SceneError>(() => SceneCodec.LoadScene(app.World, JsonNode.Parse($$$"""{"format":"icicle.scene@1",{{{body}}}}""")!.AsObject(), SceneLoadMode.Additive));
            Assert.Equal((place, "must have 2 numbers"), (error.Path, error.Reason));
        }
        Scene($$$"""
            "components":{"game.Hull":1},"entities":[{"id":"a","components":{}},{"id":"b","components":{"game.Hull":{{{bad}}}}}]
            """, "entities[1].components.game.Hull.points[1]");
        Scene($$$"""
            "resourceVersions":{"game.Path":1},"entities":[],"resources":{"game.Path":{{{bad}}}}
            """, "resources.game.Path.points[1]");

        var pasted = Assert.Throws<IcicleError>(() => ComponentSnippet.Paste(app.World, [target], """
            format = "icicle.components@1"
            [versions]
            "game.Hull" = 1
            [components."game.Hull"]
            points = [[0, 1], [2]]
            """));
        Assert.Equal("text.components.game.Hull.points[1]", pasted.Path);
    }

    [Fact]
    public async Task AWrongElementOfAVectorIsNamedByItsPlace()
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());

        var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(JsonNode.Parse(
            """[{"op":"spawn","components":{"icicle.Transform":{"translation":[0,"up",0]}}}]""")!.AsArray()));

        Assert.Equal("Invalid params: \"ops[0].components.icicle.Transform.translation[1]\" must be a number.", error.Message);
    }

    [Fact]
    public async Task AnyExceptionOfASerializerNamesTheValueItCouldNotReadOrSave()
    {
        static ValueSerializer<string> Broken() => new(
            static s => s is "unsavable" ? throw new InvalidOperationException("no pen") : JsonValue.Create(s),
            static j => j!.GetValue<string>() is "unreadable" ? throw new FormatException("no glasses") : j.GetValue<string>());
        var note = ComponentDefinition.DefineObject<string>("game.Note", serializer: Broken());
        var board = ResourceDefinition.DefineObject<string>("game.Board", serializer: Broken());
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [note, board]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var target = app.World.Spawn(CoreComponents.SceneId.Init("target"));

        var op = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(JsonNode.Parse(
            """[{"op":"insert","entity":"target","components":{"game.Note":"unreadable"}}]""")!.AsArray()));
        Assert.Equal(
            (IcicleErrorCodes.InvalidParams, "Invalid params: \"ops[0].components.game.Note\" could not be read: no glasses."),
            (op.Code, op.Message));

        var load = Assert.Throws<SceneError>(() => SceneCodec.LoadScene(app.World, JsonNode.Parse(
            """{"format":"icicle.scene@1","components":{"game.Note":1},"entities":[{"id":"a","components":{"game.Note":"unreadable"}}]}""")!.AsObject(), SceneLoadMode.Additive));
        Assert.Equal("entities[0].components.game.Note could not be read: no glasses", load.Message);
        Assert.IsType<FormatException>(load.InnerException);

        void SaveFails(string expected, Action save)
        {
            var error = Assert.Throws<SceneError>(save);
            Assert.Equal(expected, error.Message);
            Assert.IsType<InvalidOperationException>(error.InnerException);
        }
        app.World.Insert(target, note, "unsavable");
        SaveFails("entities[0].components.game.Note could not be saved: no pen", () => SceneCodec.SaveScene(app.World));
        SaveFails($"game.Note of {target} could not be saved: no pen", () => WorldHasher.Compute(app.World));
        var get = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("world.get_components", new() { ["entity"] = "target" }));
        Assert.Contains($"game.Note of {target} could not be saved: no pen", get.Message);
        app.World.Remove(target, note);
        app.World.InsertObjectResource(board, "unsavable");
        SaveFails("resources.game.Board could not be saved: no pen", () => SceneCodec.SaveScene(app.World));
        SaveFails("game.Board could not be saved: no pen", () => WorldHasher.Compute(app.World));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("component")]
    [InlineData("edited")]
    public async Task RestoringIncomingReferencesSkipsMissingOwnersButDetectsEdits(string change)
    {
        var link = ComponentDefinition.Define("game.Link", ComponentSchema.Create(("to", FieldSchema.EntityRef)));
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [link]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var world = app.World;
        var target = world.Spawn(CoreComponents.SceneId.Init("target"));
        var owner = world.Spawn(link.Init(("to", target)));
        var result = await client.ApplyWorldOpsAsync(JsonNode.Parse("""[{"op":"despawn","entity":"target"}]""")!.AsArray());
        var inverse = result!["inverse"]!.AsArray();

        if (change == "edited")
        {
            world.Insert(owner, link.Init(("to", owner)));
            var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(inverse));
            Assert.Equal(IcicleErrorCodes.Conflict, error.Code);
            Assert.Null(world.FindBySceneId("target"));
            Assert.Equal(owner, world.Get(owner, link)!["to"]);
            return;
        }

        if (change == "owner") world.Despawn(owner);
        else world.Remove(owner, link);
        var applied = await client.ApplyWorldOpsAsync(inverse);
        Assert.NotNull(world.FindBySceneId("target"));
        Assert.Null(applied!["results"]!.AsArray()[^1]);
        Assert.True(!world.Alive(owner) || world.Get(owner, link) is null);
    }

    [Fact]
    public async Task DespawnUndoReattachesIncomingReferencesWithoutRevertingUnrelatedEdits()
    {
        var schema = ComponentSchema.Create(("links", FieldSchema.Array(FieldSchema.EntityRef, 2)), ("count", FieldSchema.U32));
        var link = ComponentDefinition.Define("game.Link", schema);
        var target = ResourceDefinition.Define("game.Target", schema);
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [link, target]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var world = app.World;
        var root = world.Spawn(CoreComponents.SceneId.Init("root"));
        var child = world.Spawn(CoreComponents.SceneId.Init("child"), CoreComponents.ChildOf.Init(("parent", root)));
        var a = world.Spawn(link.Init(("links", new[] { root, child })));
        world.InsertResource(target, ("links", new[] { child, a }));

        var result = await client.ApplyWorldOpsAsync(JsonNode.Parse("""[{"op":"despawn","entity":"root"}]""")!.AsArray());
        world.Insert(a, link.Init(("links", new[] { root, child }), ("count", 7u)));
        world.InsertResource(target, ("links", new[] { child, a }), ("count", 8u));
        await client.ApplyWorldOpsAsync(result!["inverse"]!.AsArray());

        var newRoot = world.FindBySceneId("root")!.Value;
        var newChild = world.FindBySceneId("child")!.Value;
        Assert.Equal([newRoot, newChild], ((object[])world.Get(a, link)!["links"]!).Cast<Entity>());
        Assert.Equal([newChild, a], ((object[])world.GetResource(target)["links"]!).Cast<Entity>());
        Assert.Equal(7u, world.Get(a, link)!["count"]);
        Assert.Equal(8u, world.GetResource(target)["count"]);
    }

    [Theory]
    [InlineData("spawn")]
    [InlineData("insert")]
    [InlineData("mutate")]
    public async Task ChildOfRejectsDeadParentsBeforeWriting(string op)
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var parent = app.World.Spawn();
        var target = app.World.Spawn(CoreComponents.SceneId.Init("child"), CoreComponents.ChildOf.Init(("parent", parent)));
        var gone = app.World.Spawn();
        app.World.Despawn(gone);
        var write = new JsonObject
        {
            ["op"] = op,
            ["components"] = new JsonObject { ["icicle.ChildOf"] = new JsonObject { ["parent"] = gone.Raw } },
        };
        if (op != "spawn") write["entity"] = "child";
        var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(new JsonArray(write)));

        Assert.Equal(IcicleErrorCodes.NoEntity, error.Code);
        Assert.Equal([target], app.World.Children(parent));
    }

    [Theory]
    [InlineData("removed")]
    [InlineData("moved")]
    [InlineData("parentRemoved")]
    public async Task UndoRequiresTheOldParentButToleratesAStaleSibling(string change)
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var world = app.World;
        var parent = world.Spawn(CoreComponents.SceneId.Init("parent"));
        var child = world.Spawn(CoreComponents.SceneId.Init("child"), CoreComponents.ChildOf.Init(("parent", parent)));
        var next = world.Spawn(CoreComponents.ChildOf.Init(("parent", parent)));
        var last = world.Spawn(CoreComponents.ChildOf.Init(("parent", parent)));
        var result = await client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"reparent","entity":"child","parent":null}]
            """)!.AsArray());
        var undo = result!["inverse"]!.AsArray();

        if (change == "parentRemoved")
        {
            world.Despawn(parent);
            var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(undo));
            Assert.Equal(IcicleErrorCodes.NoEntity, error.Code);
            Assert.True(world.Alive(child));
            Assert.Null(world.Get(child, CoreComponents.ChildOf));
            return;
        }

        if (change == "removed") world.Despawn(next);
        else world.Remove(next, CoreComponents.ChildOf);
        await client.ApplyWorldOpsAsync(undo);
        Assert.Equal([last, child], world.Children(parent));
    }

    [Fact]
    public async Task UndoRedirectsComponentAndResourceFieldsToRecreatedEntities()
    {
        var schema = ComponentSchema.Create(("to", FieldSchema.EntityRef), ("count", FieldSchema.U32));
        var link = ComponentDefinition.Define("game.Link", schema);
        var target = ResourceDefinition.Define("game.Target", schema);
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [link, target]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var b = app.World.Spawn(CoreComponents.SceneId.Init("b"));
        var a = app.World.Spawn(CoreComponents.SceneId.Init("a"), link.Init(("to", b), ("count", 0u)));
        app.World.InsertResource(target, ("to", b), ("count", 0u));
        var result = await client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"mutate","entity":"a","components":{"game.Link":{"to":"a","count":3}}},
             {"op":"set_resource","resource":"game.Target","value":{"to":"a","count":4}},
             {"op":"despawn","entity":"b"}]
            """)!.AsArray());

        await client.ApplyWorldOpsAsync(result!["inverse"]!.AsArray());
        var restored = app.World.FindBySceneId("b")!.Value;
        Assert.NotEqual(b, restored);
        Assert.Equal(restored, app.World.Get(a, link)!["to"]);
        Assert.Equal(restored, app.World.GetResource(target)["to"]);
        Assert.Equal(0u, app.World.Get(a, link)!["count"]);
        Assert.Equal(0u, app.World.GetResource(target)["count"]);
    }

    [Fact]
    public async Task KeepWorldTransformReadsParentsChangedInTheSameBatch()
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var parent = app.World.Spawn(CoreComponents.SceneId.Init("parent"), CoreComponents.Transform.Init());
        var child = app.World.Spawn(CoreComponents.SceneId.Init("child"), CoreComponents.ChildOf.Init(("parent", parent)),
            CoreComponents.Transform.Init(("translation", new float[] { 1, 0, 0 })));
        app.Step(0);

        await client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"mutate","entity":"parent","components":{"icicle.Transform":{"translation":[10,0,0]}}},
             {"op":"reparent","entity":"child","parent":null,"keepWorldTransform":true}]
            """)!.AsArray());

        Assert.Equal(11f, ((float[])app.World.Get(child, CoreComponents.Transform)!["translation"]!)[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UndoRemovesOnlyNewlyRequiredComponents(bool paste)
    {
        var existing = ComponentDefinition.DefineTag("game.Existing");
        var extra = ComponentDefinition.DefineTag("game.Extra");
        var leaf = ComponentDefinition.Define("game.Leaf", ComponentSchema.Create(("amount", FieldSchema.U32)),
            requires: [existing, extra]);
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [existing, extra, leaf]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var e = app.World.Spawn(CoreComponents.SceneId.Init("target"), existing.Init());
        var before = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();
        var undo = paste
            ? ComponentSnippet.Paste(app.World, [e], """
                format = "icicle.components@1"
                [versions]
                "game.Leaf" = 1
                [components."game.Leaf"]
                amount = 4
                """).Inverse
            : (await client.ApplyWorldOpsAsync(JsonNode.Parse("""
                [{"op":"insert","entity":"target","components":{"game.Leaf":{"amount":4}}}]
                """)!.AsArray()))!["inverse"]!.AsArray();
        await client.ApplyWorldOpsAsync(undo);
        Assert.Equal(before, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task PasteUndoRestoresTheOrderOfMultipleSiblings()
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var p = app.World.Spawn(CoreComponents.SceneId.Init("parent"));
        var first = app.World.Spawn(CoreComponents.ChildOf.Init(("parent", p)));
        var second = app.World.Spawn(CoreComponents.ChildOf.Init(("parent", p)));
        var last = app.World.Spawn(CoreComponents.ChildOf.Init(("parent", p)));
        app.World.Spawn(CoreComponents.SceneId.Init("other"));

        var result = ComponentSnippet.Paste(app.World, [first, second], """
            format = "icicle.components@1"
            [versions]
            "icicle.ChildOf" = 1
            [components."icicle.ChildOf"]
            parent = "other"
            """);
        await client.ApplyWorldOpsAsync(result.Inverse);

        Assert.Equal([first, second, last], app.World.Children(p));
    }

    [Theory]
    [InlineData("insert")]
    [InlineData("mutate")]
    [InlineData("remove")]
    public async Task UndoingChildOfChangesRestoresSiblingOrder(string op)
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var p = app.World.Spawn(CoreComponents.SceneId.Init("parent"));
        app.World.Spawn(CoreComponents.SceneId.Init("first"), CoreComponents.ChildOf.Init(("parent", p)));
        app.World.Spawn(CoreComponents.SceneId.Init("second"), CoreComponents.ChildOf.Init(("parent", p)));
        app.World.Spawn(CoreComponents.SceneId.Init("other"));
        var before = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();
        var write = new JsonObject
        {
            ["op"] = op,
            ["entity"] = "first",
            ["components"] = op == "remove"
                ? new JsonArray("icicle.ChildOf")
                : new JsonObject { ["icicle.ChildOf"] = new JsonObject { ["parent"] = "other" } },
        };
        var result = await client.ApplyWorldOpsAsync(new JsonArray(write));
        await client.ApplyWorldOpsAsync(result!["inverse"]!.AsArray());
        Assert.Equal(before, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task DuplicateFollowsOriginalAndUndoKeepsOtherSiblingsInPlace()
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var a = app.World.Spawn(CoreComponents.SceneId.Init("a"));
        var b = app.World.Spawn(CoreComponents.SceneId.Init("b"));

        var result = await client.CallAsync("world.duplicate", new JsonObject { ["entity"] = "a" });
        Assert.True(ValueCodec.TryDecodeEntityId(result!["entity"], out var copy));
        Assert.Equal([a, copy, b], app.World.Roots());

        var undo = await client.ApplyWorldOpsAsync(result["inverse"]!.AsArray());
        Assert.Equal([a, b], app.World.Roots());
        await client.ApplyWorldOpsAsync(undo!["inverse"]!.AsArray());
        Assert.Equal(3, app.World.Roots().Count);
        Assert.Equal(b, app.World.Roots()[2]);
    }

    [Fact]
    public async Task DespawnInverseRestoresRootOrder()
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        foreach (var id in new[] { "a", "b", "c" }) app.World.Spawn(CoreComponents.SceneId.Init(id));
        var before = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();

        var result = await client.ApplyWorldOpsAsync(JsonNode.Parse("""[{"op":"despawn","entity":"b"}]""")!.AsArray());
        await client.ApplyWorldOpsAsync(result!["inverse"]!.AsArray());

        Assert.Equal(before, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());
    }

    private static async Task<App> StartHierarchyAsync()
    {
        var app = App.Create(new AppOptions(Plugins: [TransformPlugin.Instance, InspectionPlugin.Instance]));
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task InvalidBeforeLeavesParentTransformAndOrderUnchanged()
    {
        await using var app = await StartHierarchyAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var world = app.World;
        world.Spawn(CoreComponents.SceneId.Init("parent"),
            CoreComponents.Transform.Init(("translation", new float[] { 10, 0, 0 })));
        world.Spawn(CoreComponents.SceneId.Init("target"), CoreComponents.Transform.Init());
        world.Spawn(CoreComponents.SceneId.Init("other"));
        var before = (await client.WorldHashAsync())!["hash"]!.GetValue<string>();

        var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"reparent","entity":"target","parent":"parent","before":"other","keepWorldTransform":true}]
            """)!.AsArray()));

        Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code);
        Assert.Equal(before, (await client.WorldHashAsync())!["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task UndoRebasesSubtreeReferencesWithoutChangingLiteralText()
    {
        var link = ComponentDefinition.Define("game.Link", ComponentSchema.Create(
            ("label", FieldSchema.FixedString(16)), ("target", FieldSchema.EntityRef)));
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [link]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var root = app.World.Spawn(CoreComponents.SceneId.Init("root"));
        var child = app.World.Spawn(CoreComponents.SceneId.Init("child"), CoreComponents.ChildOf.Init(("parent", root)));
        app.World.Insert(root, link.Init(("label", "~0"), ("target", child)));
        var result = await client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"despawn","entity":"root"},{"op":"spawn","sceneId":"another"}]
            """)!.AsArray());

        await client.ApplyWorldOpsAsync(result!["inverse"]!.AsArray());
        var restoredRoot = app.World.FindBySceneId("root")!.Value;
        var restoredChild = app.World.FindBySceneId("child")!.Value;
        Assert.Equal("~0", app.World.Get(restoredRoot, link)!["label"]);
        Assert.Equal(restoredChild, app.World.Get(restoredRoot, link)!["target"]);
        Assert.Equal(restoredRoot, app.World.Get(restoredChild, CoreComponents.ChildOf)!["parent"]);
    }

    [Fact]
    public async Task InsertAndUndoKeepAssetReferencesAndFillOmittedFields()
    {
        var render = ComponentDefinition.Define("game.Render", ComponentSchema.Create(
            ("scene", FieldSchema.AssetRef("icicle.scene")), ("weight", FieldSchema.F32.Default(0.5f))));
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/a.scene"] = "format = \"icicle.scene@1\"",
            ["assets/b.scene"] = "format = \"icicle.scene@1\"",
        });
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [render, source]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection.CreateHandler());
        var first = app.Assets.Load("icicle.scene:assets/a.scene");
        var second = app.Assets.Load("icicle.scene:assets/b.scene");
        var target = app.World.Spawn(CoreComponents.SceneId.Init("root"), render.Init(("scene", first), ("weight", 1f)));

        var result = await client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"insert","entity":"root","components":{"game.Render":{"scene":"icicle.scene:assets/b.scene"}}}]
            """)!.AsArray());
        Assert.Equal(second, app.World.Get(target, render)!["scene"]);
        Assert.Equal(0.5f, app.World.Get(target, render)!["weight"]);

        await client.ApplyWorldOpsAsync(result!["inverse"]!.AsArray());
        Assert.Equal(first, app.World.Get(target, render)!["scene"]);
        Assert.Equal(1f, app.World.Get(target, render)!["weight"]);
    }

    private static readonly ComponentDefinition Health = ComponentDefinition.Define("game.Health", ComponentSchema.Create(("hp", FieldSchema.U32.Default(5u))));
    private static readonly ComponentDefinition Link = ComponentDefinition.Define("game.Link", ComponentSchema.Create(("to", FieldSchema.EntityRef), ("note", FieldSchema.U32)));
    private static readonly ResourceDefinition Score = ResourceDefinition.Define("game.Score", ComponentSchema.Create(("best", FieldSchema.U32)));
    private static readonly ValueSerializer<JsonObject> Entries = new(static map => map.DeepClone(), static json => json!.DeepClone().AsObject());
    private static readonly ComponentDefinition Bag = ComponentDefinition.DefineObject<JsonObject>("game.Bag", serializer: Entries);
    private static readonly ResourceDefinition Stash = ResourceDefinition.DefineObject<JsonObject>("game.Stash", serializer: Entries);

    private static async Task<(App App, ProtocolClient Client)> StartGameAsync()
    {
        var game = new PluginDefinition("game.test", requires: [TransformPlugin.Instance, InspectionPlugin.Instance], register: [Health, Link, Score, Bag, Stash]);
        var app = App.Create(new AppOptions(Plugins: [game]));
        await app.StartAsync();
        return (app, new ProtocolClient(app.Inspection.CreateHandler()));
    }

    private static async Task<string> HashAsync(ProtocolClient client) => (await client.WorldHashAsync())!["hash"]!.GetValue<string>();

    private static async Task<JsonArray> ApplyAsync(ProtocolClient client, string ops) => await ApplyAsync(client, JsonNode.Parse(ops)!.AsArray());

    private static async Task<JsonArray> ApplyAsync(ProtocolClient client, JsonArray ops) =>
        (JsonArray)(await client.ApplyWorldOpsAsync((JsonArray)ops.DeepClone()))!["inverse"]!.DeepClone();

    [Theory]
    [InlineData("""{"op":"insert","entity":"a","components":{"game.Health":{"hp":2}}}""", """{"op":"insert","entity":"a","components":{"game.Health":{"hp":3}}}""")]
    [InlineData("""{"op":"mutate","entity":"a","components":{"game.Health":{"hp":2}}}""", """{"op":"remove","entity":"a","components":["game.Health"]}""")]
    [InlineData("""{"op":"insert","entity":"a","components":{"game.Link":{"to":"b"}}}""", """{"op":"mutate","entity":"a","components":{"game.Link":{"to":"a"}}}""")]
    [InlineData("""{"op":"remove","entity":"a","components":["game.Health"]}""", """{"op":"insert","entity":"a","components":{"game.Health":{"hp":3}}}""")]
    [InlineData("""{"op":"reparent","entity":"a","parent":"b"}""", """{"op":"reparent","entity":"a","parent":"c"}""")]
    [InlineData("""{"op":"reparent","entity":"a","parent":"b","keepWorldTransform":true}""", """{"op":"mutate","entity":"a","components":{"icicle.Transform":{"translation":[7,7,7]}}}""")]
    [InlineData("""{"op":"insert","entity":"a","components":{"icicle.ChildOf":{"parent":"b"}}}""", """{"op":"reparent","entity":"a","parent":"c"}""")]
    [InlineData("""{"op":"set_resource","resource":"game.Score","value":{"best":2}}""", """{"op":"set_resource","resource":"game.Score","value":{"best":3}}""")]
    [InlineData("""{"op":"spawn","sceneId":"new","components":{"game.Health":{}}}""", """{"op":"mutate","entity":"new","components":{"game.Health":{"hp":3}}}""")]
    [InlineData("""{"op":"spawn","sceneId":"new","components":{}}""", """{"op":"insert","entity":"new","components":{"game.Health":{}}}""")]
    [InlineData("""{"op":"spawn","sceneId":"new","components":{}}""", """{"op":"spawn","sceneId":"below","components":{"icicle.ChildOf":{"parent":"new"}}}""")]
    [InlineData("""{"op":"spawn","sceneId":"new","components":{}},{"op":"spawn","sceneId":"below","components":{"icicle.ChildOf":{"parent":"~0"}}}""", """{"op":"insert","entity":"below","components":{"game.Health":{}}}""")]
    [InlineData("""{"op":"insert","entity":"a","components":{"game.Health":{"hp":2}}}""", """{"op":"despawn","entity":"a"}""")]
    [InlineData("""{"op":"insert","entity":"a","components":{"game.Bag":{"x":1}}}""", """{"op":"insert","entity":"a","components":{"game.Bag":{"x":1,"y":2}}}""")]
    [InlineData("""{"op":"set_resource","resource":"game.Stash","value":{"x":1}}""", """{"op":"set_resource","resource":"game.Stash","value":{"x":1,"y":2}}""")]
    [InlineData("""{"op":"spawn","sceneId":"new","components":{"game.Bag":{"x":1}}}""", """{"op":"insert","entity":"new","components":{"game.Bag":{"x":1,"y":2}}}""")]
    public async Task UndoingWhatAnotherClientChangedSinceIsAConflictUnlessForced(string edit, string since)
    {
        var (app, client) = await StartGameAsync();
        await using var _ = app;
        await ApplyAsync(client, """
            [{"op":"spawn","sceneId":"a","components":{"icicle.Transform":{"translation":[1,0,0]},"game.Health":{"hp":1}}},
             {"op":"spawn","sceneId":"b","components":{"icicle.Transform":{"translation":[0,2,0]}}},
             {"op":"spawn","sceneId":"c","components":{"icicle.Transform":{}}},
             {"op":"set_resource","resource":"game.Stash","value":{}}]
            """);

        var undo = await ApplyAsync(client, $"[{edit}]");
        await ApplyAsync(client, $"[{since}]");
        var changed = await HashAsync(client);
        var error = await Assert.ThrowsAsync<IcicleError>(() => ApplyAsync(client, undo));

        Assert.Equal(IcicleErrorCodes.Conflict, error.Code);
        Assert.Equal(changed, await HashAsync(client));

        foreach (var op in undo) op!.AsObject().Remove("expect");
        await ApplyAsync(client, undo);
        Assert.Null(app.World.FindBySceneId("new"));
        Assert.Null(app.World.FindBySceneId("below"));
        Assert.Equal(0u, app.World.GetResource(Score)["best"]);
        Assert.Empty(app.World.GetObjectResource<JsonObject>(Stash)!);
        if (app.World.FindBySceneId("a") is { } a)
            Assert.Equal(1u, app.World.Get(a, Health)!["hp"]);
    }

    [Theory]
    [InlineData("""{"op":"mutate","entity":"a","components":{"game.Health":{"hp":2}}}""")]
    [InlineData("""{"op":"insert","entity":"a","components":{"game.Link":{"to":"b","note":1}}}""")]
    [InlineData("""{"op":"mutate","entity":"b","components":{"game.Link":{"to":"b","note":1}}}""")]
    [InlineData("""{"op":"insert","entity":"a","components":{"icicle.SceneId":"renamed"}},{"op":"mutate","entity":"renamed","components":{"game.Health":{"hp":2}}}""")]
    [InlineData("""{"op":"reparent","entity":"b","parent":"a"}""")]
    [InlineData("""{"op":"spawn","sceneId":"new","components":{"icicle.ChildOf":{"parent":"a"},"game.Link":{"to":"a"}}}""")]
    [InlineData("""{"op":"set_resource","resource":"game.Score","value":{"best":2}},{"op":"spawn","sceneId":"new","components":{"game.Link":{"to":"b"}}},{"op":"spawn","sceneId":"below","components":{"icicle.ChildOf":{"parent":"~1"}}}""")]
    public async Task EditsOfNamedEntitiesUndoAndRedoInOrderAcrossTheirDespawns(string edit)
    {
        var (app, client) = await StartGameAsync();
        await using var _ = app;
        await ApplyAsync(client, """
            [{"op":"spawn","sceneId":"a","components":{"icicle.Transform":{},"game.Health":{"hp":1}}},
             {"op":"spawn","sceneId":"b","components":{"icicle.Transform":{},"game.Link":{"to":"a"}}}]
            """);
        var hashes = new List<string> { await HashAsync(client) };
        var steps = new List<JsonArray>();
        foreach (var ops in new[] { $"[{edit}]", """[{"op":"despawn","entity":"b"}]""", null })
        {
            var gone = app.World.FindBySceneId("a") is null ? "renamed" : "a";
            steps.Add(await ApplyAsync(client, ops ?? $$"""[{"op":"despawn","entity":"{{gone}}"}]"""));
            hashes.Add(await HashAsync(client));
        }

        for (var cycle = 0; cycle < 3; cycle++)
        {
            for (var i = steps.Count - 1; i >= 0; i--)
            {
                steps[i] = await ApplyAsync(client, steps[i]);
                Assert.Equal(hashes[i], await HashAsync(client));
            }
            for (var i = 0; i < steps.Count; i++)
            {
                steps[i] = await ApplyAsync(client, steps[i]);
                Assert.Equal(hashes[i + 1], await HashAsync(client));
            }
        }
    }

    [Fact]
    public async Task OneBatchUndoesAcrossTheDespawnsOfEntitiesWithoutSceneIds()
    {
        var (app, client) = await StartGameAsync();
        await using var _ = app;
        var x = app.World.Spawn();
        var y = app.World.Spawn(Link.Init(("to", x)));
        var before = await HashAsync(client);

        var undo = await ApplyAsync(client, $$"""
            [{"op":"mutate","entity":{{y.Raw}},"components":{"game.Link":{"note":1} } },
             {"op":"spawn","components":{"game.Link":{"to":{{x.Raw}} } } },
             {"op":"insert","entity":"~1","components":{"game.Health":{} } },
             {"op":"insert","entity":{{x.Raw}},"components":{"game.Link":{"to":{{x.Raw}} } } },
             {"op":"despawn","entity":{{x.Raw}} },
             {"op":"despawn","entity":"~1"}]
            """);
        for (var cycle = 0; cycle < 3; cycle++)
        {
            var redo = await ApplyAsync(client, undo);
            Assert.Equal(before, await HashAsync(client));
            undo = await ApplyAsync(client, redo);
        }
    }

    [Fact]
    public async Task ADuplicateIsNamedAfterItsOriginalAndCanBeDuplicatedItself()
    {
        var (app, client) = await StartGameAsync();
        await using var _ = app;
        await ApplyAsync(client, """
            [{"op":"spawn","sceneId":"lamp","components":{}},
             {"op":"spawn","sceneId":"bulb-7","components":{"icicle.ChildOf":{"parent":"~0"}}},
             {"op":"spawn","components":{"icicle.ChildOf":{"parent":"~0"}}},
             {"op":"spawn","sceneId":"lamp-2","components":{}}]
            """);
        async Task<string> DuplicateAsync(string id)
        {
            var answer = (await client.CallAsync("world.duplicate", new JsonObject { ["entity"] = id }))!;
            var copy = answer["sceneId"]!.GetValue<string>();
            Assert.Equal(app.World.FindBySceneId(copy)!.Value.Raw, answer["entity"]!.GetValue<ulong>());
            return copy;
        }

        Assert.Equal("lamp-1", await DuplicateAsync("lamp"));
        Assert.Equal("lamp-3", await DuplicateAsync("lamp-1"));
        var children = app.World.Children(app.World.FindBySceneId("lamp-3")!.Value);
        Assert.Equal(["bulb-2", null], children.Select(e => ValueCodec.SceneIdOf(app.World, e)));
        var unnamed = (await client.CallAsync("world.duplicate", new JsonObject { ["entity"] = children[1].Raw }))!.AsObject();
        Assert.False(unnamed.ContainsKey("sceneId"));
    }

    [Theory]
    [InlineData("""{"op":"reparent","entity":"a","parnet":"b"}""", "ops[0].parnet")]
    [InlineData("""{"op":"reparent","entity":"a"}""", "ops[0].parent")]
    [InlineData("""{"op":"insert","entity":"a","component":{}}""", "ops[0].component")]
    [InlineData("""{"op":"despawn","entity":"a","expects":{}}""", "ops[0].expects")]
    [InlineData("""{"op":"set_resource","resource":"game.Score"}""", "ops[0].value")]
    [InlineData("""{"op":"move","entity":"a"}""", "ops[0].op")]
    [InlineData("""{"entity":"a"}""", "ops[0].op")]
    public async Task AWorldOpWithAKeyItDoesNotKnowOrWithoutOneItNeedsIsRefused(string op, string path)
    {
        var (app, client) = await StartGameAsync();
        await using var _ = app;
        await ApplyAsync(client, """[{"op":"spawn","sceneId":"b","components":{}},{"op":"spawn","sceneId":"a","components":{"icicle.ChildOf":{"parent":"b"}}}]""");
        var before = await HashAsync(client);

        var error = await Assert.ThrowsAsync<IcicleError>(() => ApplyAsync(client, $"[{op}]"));

        Assert.Equal((IcicleErrorCodes.InvalidParams, path), (error.Code, error.Path));
        Assert.Equal(before, await HashAsync(client));
        if (op.Contains("reparent"))
        {
            var fields = JsonNode.Parse(op)!.AsObject();
            fields.Remove("op");
            var one = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync("world.reparent_entity", fields));
            Assert.Equal((IcicleErrorCodes.InvalidParams, path["ops[0].".Length..]), (one.Code, one.Path));
        }
    }
}
