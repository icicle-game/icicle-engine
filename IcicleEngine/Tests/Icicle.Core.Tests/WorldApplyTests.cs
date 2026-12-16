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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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

    [Fact]
    public async Task UndoClearsNonParentReferencesThatAreNoLongerAlive()
    {
        var schema = ComponentSchema.Create(("to", FieldSchema.EntityRef));
        var link = ComponentDefinition.Define("game.Link", schema);
        var target = ResourceDefinition.Define("game.Target", schema);
        var plugin = new PluginDefinition("game.test", requires: [InspectionPlugin.Instance], register: [link, target]);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        app.World.InsertObjectResource(fragile, "unloadable");

        var error = await Assert.ThrowsAsync<IcicleError>(() => client.ApplyWorldOpsAsync(JsonNode.Parse("""
            [{"op":"set_resource","resource":"game.Fragile","value":"loaded"},
             {"op":"set_resource","resource":"game.Missing","value":{}}]
            """)!.AsArray()));

        Assert.Equal(IcicleErrorCodes.BadState, error.Code);
        Assert.Contains("game.Missing", error.Message);
        Assert.Contains("cannot load it", error.Message);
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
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
}
