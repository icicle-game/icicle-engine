using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

/// <summary>What one Scene Override entry does to an Entity's Components, applied directly, folded into another entry, recorded and reverted.</summary>
public sealed class SceneEntityOverrideTests
{
    private static readonly ComponentDefinition Spot = ComponentDefinition.Define(
        "game.Spot",
        ComponentSchema.Create(("pos", FieldSchema.Vec3f), ("size", FieldSchema.F32.Default(1f))));

    private static readonly ComponentDefinition Lamp = ComponentDefinition.Define(
        "game.Lamp", ComponentSchema.Create(("power", FieldSchema.F32)), requires: [Spot]);

    private static readonly ComponentDefinition Lit = ComponentDefinition.DefineTag("game.Lit", requires: [Lamp]);

    private static readonly ComponentDefinition Note = ComponentDefinition.DefineObject<string>(
        "game.Note",
        serializer: new ValueSerializer<string>(static s => JsonNode.Parse(s), static json => json!.ToJsonString()));

    private static readonly string[] Ids = [Spot.Id, Lamp.Id, Lit.Id, Note.Id];

    private static readonly Dictionary<string, string[]> Requires = new()
    {
        [Spot.Id] = [],
        [Lamp.Id] = [Spot.Id],
        [Lit.Id] = [Lamp.Id, Spot.Id],
        [Note.Id] = [],
    };

    private static readonly string[] Starts =
    [
        .. from spot in new[] { null, """ "game.Spot": {"pos": [1, 1, 1], "size": 2} """ }
           from lamp in new[] { null, """ "game.Lamp": {"power": 1} """ }
           from lit in new[] { null, """ "game.Lit": {} """ }
           select "{" + string.Join(",", new[] { spot, lamp, lit }.OfType<string>()) + "}",
    ];

    private static World NewWorld() =>
        new(App.Assemble([new PluginDefinition("game.entries", register: [Spot, Lamp, Lit, Note])]).Registry);

    private static JsonObject Json(string text) => JsonNode.Parse(text)!.AsObject();

    private static SceneEntityOverride Entry(string text) => SceneEntityOverride.FromJson(Json(text));

    private static SceneOverrideSet On(SceneEntityOverride entry) => new(
        versions: Ids.ToDictionary(static id => id, static _ => 1),
        entities: new Dictionary<string, SceneEntityOverride> { ["node"] = entry });

    /// <summary>A Scene with the Entity "node" holding <paramref name="components"/>, or without Entities when they are null.</summary>
    private static JsonObject Scene(string? components) => new()
    {
        ["format"] = "icicle.scene@1",
        ["components"] = new JsonObject(Ids.Select(static id => KeyValuePair.Create(id, (JsonNode?)1))),
        ["entities"] = components is null
            ? new JsonArray()
            : new JsonArray(new JsonObject { ["id"] = "node", ["components"] = Json(components) }),
    };

    /// <summary>The Scene and the inner overrides that give "node" these Components: listed by the Scene, or as an added Entity.</summary>
    private static (JsonObject Scene, SceneOverrideSet Inner) Start(string components, bool added, SceneEntityOverride? inner = null) => added
        ? (Scene(null), new SceneOverrideSet(Ids.ToDictionary(static id => id, static _ => 1), addedEntities: [new("node", null, Json(components))]))
        : (Scene(components), On(inner ?? SceneEntityOverride.Empty));

    private static JsonObject Folded(World world, JsonObject scene, SceneOverrideSet inner, SceneEntityOverride outer) =>
        SceneOverrides.ApplyToDocument(
            world, scene, SceneOverrides.Merge(world.Registry, inner, On(outer), ScenePathMap.OfDocument(world, scene, inner)));

    private static JsonObject InTurn(World world, JsonObject scene, SceneOverrideSet inner, SceneEntityOverride outer) =>
        SceneOverrides.ApplyToDocument(world, SceneOverrides.ApplyToDocument(world, scene, inner), On(outer));

    /// <summary>The Components "node" spawns with: every field, and every Component another one requires.</summary>
    private static string Spawned(JsonObject scene)
    {
        var components = scene["entities"]![0]!["components"]!.AsObject();
        var ids = components.SelectMany(static c => Requires[c.Key].Append(c.Key)).Distinct().Order(StringComparer.Ordinal);
        string Field(string id, string field, string otherwise) => components[id]?[field]?.ToJsonString() ?? otherwise;
        return string.Join("; ", ids.Select(id => id switch
        {
            "game.Spot" => $"Spot {Field(id, "pos", "[0,0,0]")} {Field(id, "size", "1")}",
            "game.Lamp" => $"Lamp {Field(id, "power", "0")}",
            "game.Note" => $"Note {components[id]!.ToJsonString()}",
            _ => id,
        }));
    }

    private static (string? Components, SceneError? Error) Try(Func<JsonObject> scene)
    {
        try { return (Spawned(scene()), null); }
        catch (SceneError error) { return (null, error); }
    }

    /// <summary>Every entry that says nothing about a Component, or sets, adds or removes it, for Spot, Lamp and Lit.</summary>
    private static List<SceneEntityOverride> Entries(string spotSet, string spotAdd, int lampSet, int lampAdd)
    {
        (string? Section, string Value)[] spot = [(null, ""), ("set", spotSet), ("add", spotAdd), ("remove", "")];
        (string? Section, string Value)[] lamp =
            [(null, ""), ("set", $$"""{"power": {{lampSet}}}"""), ("add", $$"""{"power": {{lampAdd}}}"""), ("remove", "")];
        (string? Section, string Value)[] lit = [(null, ""), ("add", "{}"), ("remove", "")];
        return
        [
            .. from s in spot
               from l in lamp
               from t in lit
               select Of((Spot.Id, s), (Lamp.Id, l), (Lit.Id, t)),
        ];

        static SceneEntityOverride Of(params (string Id, (string? Section, string Value) Op)[] ops)
        {
            Dictionary<string, JsonNode?> In(string section) =>
                ops.Where(o => o.Op.Section == section).ToDictionary(static o => o.Id, static o => (JsonNode?)Json(o.Op.Value));
            return new SceneEntityOverride(In("set"), In("add"), [.. ops.Where(static o => o.Op.Section == "remove").Select(static o => o.Id)]);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FoldingTwoEntriesEqualsApplyingThemInTurn(bool added)
    {
        using var world = NewWorld();
        var inners = added ? [SceneEntityOverride.Empty] : Entries("""{"pos": {"1": 5}, "size": 6}""", """{"pos": {"0": 7}}""", 2, 3);
        var outers = Entries("""{"pos": {"2": 8}}""", """{"size": 9}""", 4, 5);
        int same = 0, bothFail = 0;

        foreach (var start in Starts)
        {
            foreach (var entry in inners)
            {
                var (scene, inner) = Start(start, added, entry);
                var innerError = Try(() => SceneOverrides.ApplyToDocument(world, scene, inner)).Error;
                foreach (var outer in outers)
                {
                    var inTurn = Try(() => InTurn(world, scene, inner, outer));
                    var folded = Try(() => Folded(world, scene, inner, outer));
                    // An entry says nothing about the Components it was made for, so the outer one can repair the inner one.
                    if (innerError is not null && folded.Error is null)
                    {
                        var reached = outer.Set.Keys.Concat(outer.Add.Keys).Concat(outer.Remove).SelectMany(static id => Requires[id].Append(id));
                        Assert.Contains(reached, id => innerError.Message.Contains(id, StringComparison.Ordinal));
                        continue;
                    }
                    Assert.True(
                        inTurn.Components == folded.Components,
                        $"{start} + {entry.ToJson().ToJsonString()} + {outer.ToJson().ToJsonString()}:\n" +
                        $"  in turn: {inTurn.Components ?? inTurn.Error!.Message}\n  folded:  {folded.Components ?? folded.Error!.Message}");
                    if (inTurn.Error is null) same++;
                    else bothFail++;
                }
            }
        }
        Assert.True(same > 100 && bothFail > 100, $"{same} equal results and {bothFail} errors on both sides are too few to show anything.");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AnOuterSetOfAnObjectComponentReplacesTheWholeInnerValue(bool added)
    {
        using var world = NewWorld();
        var (scene, inner) = Start(
            """{"game.Note": {"text": "first", "by": "ann"}}""", added, Entry("""{"set": {"game.Note": {"text": "inner", "to": "bob"}}}"""));

        var folded = Folded(world, scene, inner, Entry("""{"set": {"game.Note": {"text": "outer"}}}"""));

        Assert.Equal("""Note {"text":"outer"}""", Spawned(folded));
    }

    [Theory]
    [InlineData("""{"set": {"game.Spot": {"size": 4}}}""", "overrides.entities.node.set.game.Spot", "target does not have Component \"game.Spot\"")]
    [InlineData("""{"remove": ["game.Lamp"]}""", "overrides.entities.node.remove", "cannot remove \"game.Lamp\" because \"game.Lit\" requires it")]
    public void AnOuterEntryAnInnerAddedEntityCannotTakeIsAnError(string outer, string path, string reason)
    {
        using var world = NewWorld();
        var (scene, inner) = Start(
            outer.Contains("remove", StringComparison.Ordinal) ? """{"game.Lamp": {"power": 1}, "game.Lit": {}}""" : """{"game.Note": {"text": "a"}}""",
            added: true);

        var error = Assert.Throws<SceneError>(() => Folded(world, scene, inner, Entry(outer)));

        Assert.Equal((path, reason), (error.Path, error.Reason));
    }

    [Fact]
    public void AnOuterRemovalTakesAComponentTheSceneAndTheInnerEntryBothGive()
    {
        using var world = NewWorld();
        var (scene, inner) = Start(
            """{"game.Lamp": {"power": 1}, "game.Note": {"text": "a"}}""", added: false, Entry("""{"add": {"game.Lamp": {"power": 2}}}"""));

        Assert.Equal("""Note {"text":"a"}""", Spawned(Folded(world, scene, inner, Entry("""{"remove": ["game.Lamp"]}"""))));
    }

    [Fact]
    public void AnIndexPatchReachesAFieldOfAComponentTheSceneDoesNotList()
    {
        using var world = NewWorld();

        var applied = SceneOverrides.ApplyToDocument(
            world, Scene("""{"game.Lamp": {"power": 1}}"""), On(Entry("""{"set": {"game.Spot": {"pos": {"1": 5}}}}""")));

        Assert.Equal("Lamp 1; Spot [0,5,0] 1", Spawned(applied));
    }

    /// <summary>An App in which "node" of a Scene Instance holds <paramref name="components"/>, as a base or an added Entity.</summary>
    private static async Task<(App App, uint Scene, Entity Instance)> StartAsync(string components, bool added = false, SceneEntityOverride? entry = null)
    {
        var (scene, overrides) = Start(components, added, entry);
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string> { ["assets/base.scene"] = "id = \"eo10000001\"\n" + TomlCodec.Emit(scene) });
        var app = App.Create(new AppOptions(
            Plugins: [new PluginDefinition("game.entries", requires: [InspectionPlugin.Instance], register: [Spot, Lamp, Lit, Note, source])],
            Mode: AppMode.Edit));
        await app.StartAsync();
        var handle = app.Assets.Load("icicle.scene:assets/base.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        return (app, handle, Spawn(app, "inst", handle, overrides));
    }

    private static Entity Spawn(App app, string id, uint scene, SceneOverrideSet? overrides) => Spawn(app, [(id, overrides)], scene)[0];

    private static Entity[] Spawn(App app, (string Id, SceneOverrideSet? Overrides)[] instances, uint scene)
    {
        var spawned = Array.ConvertAll(instances, i =>
        {
            var instance = app.World.Spawn(CoreComponents.SceneId.Init(i.Id), SceneComponents.SceneInstance.Init(("scene", scene)));
            if (i.Overrides is { IsEmpty: false }) app.World.Insert(instance, SceneComponents.SceneOverrides.Init(i.Overrides));
            return instance;
        });
        app.Step(1.0 / 60.0);
        return spawned;
    }

    private static string Live(App app, string instance)
    {
        if (app.World.FindBySceneId($"{instance}/node") is not { } node) return "not spawned";
        string Field(ComponentDefinition c, string field) => string.Join(",", app.World.Get(node, c)![field] is float[] v ? v : [(float)app.World.Get(node, c)![field]!]);
        return string.Join("; ", new[]
        {
            app.World.Get(node, Lamp) is not null ? $"Lamp {Field(Lamp, "power")}" : null,
            app.World.Get(node, Lit) is not null ? "Lit" : null,
            app.World.Get(node, Spot) is not null ? $"Spot {Field(Spot, "pos")} {Field(Spot, "size")}" : null,
        }.OfType<string>());
    }

    /// <summary>Inserts a Component with one field given, as in "game.Spot size 4", or removes one, as in "-game.Spot".</summary>
    private static Task<JsonNode?> EditAsync(App app, ProtocolClient client, string instance, string edit)
    {
        var words = edit.Split(' ');
        return client.ApplyWorldOpsAsync(new JsonArray(new JsonObject
        {
            ["op"] = edit[0] == '-' ? "remove" : "insert",
            ["entity"] = app.World.FindBySceneId($"{instance}/node")!.Value.Raw,
            ["components"] = edit[0] == '-'
                ? new JsonArray(edit[1..])
                : new JsonObject { [words[0]] = words.Length == 1 ? new JsonObject() : new JsonObject { [words[1]] = double.Parse(words[2]) } },
        }));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WhateverIsEditedOnAMemberItsRecordedOverridesSpawnTheSame(bool added)
    {
        string[] edits = ["game.Spot size 4", "game.Lamp power 3", "game.Lit", "-game.Spot", "-game.Lamp", "-game.Lit"];
        string[][] sequences = [.. from a in edits from b in edits from c in edits select new[] { a, b, c }];
        List<string> different = [];
        var edited = 0;
        foreach (var start in Starts)
        {
            var (app, scene, instance) = await StartAsync(start, added);
            await using var _ = app;
            var client = new ProtocolClient(app.Inspection!.CreateHandler());
            var overrides = app.World.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides);
            var instances = Spawn(app, [.. sequences.Select((_, i) => ($"i{i}", overrides))], scene);
            for (var i = 0; i < sequences.Length; i++)
            {
                foreach (var edit in sequences[i])
                {
                    // A Component that is not there, or that another one requires, cannot be removed.
                    try { await EditAsync(app, client, $"i{i}", edit); edited++; }
                    catch (IcicleError error) when (edit[0] == '-') { Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code); }
                }
            }

            Spawn(app, [.. instances.Select((e, i) => ($"again{i}", app.World.GetObject<SceneOverrideSet>(e, SceneComponents.SceneOverrides)))], scene);

            for (var i = 0; i < sequences.Length; i++)
            {
                if (Live(app, $"i{i}") is var live && Live(app, $"again{i}") is var again && live != again)
                    different.Add($"{start} then {string.Join(", ", sequences[i])}: edited to \"{live}\", spawned \"{again}\"");
            }
        }
        Assert.True(edited > 3000, $"Only {edited} edits were taken.");
        Assert.True(different.Count == 0, $"{different.Count} differ:\n{string.Join("\n", different.Take(20))}");
    }

    [Theory]
    [InlineData("Spot 0,0,0 1", "-game.Lamp")]
    [InlineData("Spot 0,0,0 4", "game.Spot size 4", "-game.Lamp")]
    [InlineData("Lamp 3; Spot 0,0,0 1", "-game.Lamp", "game.Lamp power 3")]
    [InlineData("Lamp 3; Spot 0,0,0 4", "game.Spot size 4", "-game.Lamp", "game.Lamp power 3")]
    [InlineData("Spot 0,0,0 4", "-game.Lamp", "game.Spot size 4")]
    [InlineData("", "-game.Lamp", "-game.Spot")]
    public async Task WhatIsEditedOnAMemberIsWhatItsRecordedOverridesSpawn(string expected, params string[] edits)
    {
        foreach (var added in new[] { false, true })
        {
            var (app, scene, instance) = await StartAsync("""{"game.Lamp": {"power": 1}}""", added);
            await using var _ = app;
            var client = new ProtocolClient(app.Inspection!.CreateHandler());
            foreach (var edit in edits) await EditAsync(app, client, "inst", edit);
            Assert.Equal(expected, Live(app, "inst"));

            Spawn(app, "again", scene, app.World.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides));

            Assert.Equal(expected, Live(app, "again"));
        }
    }

    [Fact]
    public async Task AnObjectComponentEditedToAnEmptyObjectIsRecordedAndSavedAsOne()
    {
        var (app, scene, instance) = await StartAsync("""{"game.Note": {"text": "a"}}""");
        await using var _ = app;
        await EditAsync(app, new ProtocolClient(app.Inspection!.CreateHandler()), "inst", "game.Note");

        var recorded = app.World.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides)!;
        Spawn(app, "again", scene, recorded);
        var saved = SceneCodec.ParseRaw(SceneCodec.SceneText(SceneCodec.SaveScene(app.World).Scene, app.Registry));

        Assert.Equal("{}", app.World.GetObject<string>(app.World.FindBySceneId("again/node")!.Value, Note));
        Assert.Equal(
            """{"node":{"set":{"game.Note":{}}}}""",
            saved["entities"]![0]!["components"]![SceneComponents.SceneOverrides.Id]!["entities"]!.ToJsonString());
    }

    [Fact]
    public async Task AFieldOfAnObjectComponentCannotBeRevertedOnItsOwn()
    {
        var entry = Entry("""{"set": {"game.Note": {"text": "b", "by": "ann"}}}""");
        var (app, _, instance) = await StartAsync("""{"game.Note": {"text": "a", "by": "ann"}}""", entry: entry);
        await using var __ = app;

        var error = Assert.Throws<IcicleError>(() => SceneOverrides.Revert(app.World, instance, "node", "game.Note", "text"));

        Assert.Equal((IcicleErrorCodes.InvalidParams, "field"), (error.Code, error.Path));
        Assert.Equal(
            """{"by":"ann","text":"b"}""",
            app.World.GetObject<string>(app.World.FindBySceneId("inst/node")!.Value, Note));
    }

    [Fact]
    public async Task ARevertThatLeavesOverridesTheEntityCannotTakeChangesNothing()
    {
        var entry = Entry("""{"remove": ["game.Lamp", "game.Spot"]}""");
        var (app, _, instance) = await StartAsync("""{"game.Lamp": {"power": 1}, "game.Spot": {"size": 2}}""", entry: entry);
        await using var running = app;

        var error = Assert.Throws<IcicleError>(() => SceneOverrides.Revert(app.World, instance, "node", "game.Lamp", null));

        Assert.Equal(IcicleErrorCodes.InvalidParams, error.Code);
        Assert.Contains("cannot remove \"game.Spot\" because \"game.Lamp\" requires it", error.Message, StringComparison.Ordinal);
        Assert.Equal("", Live(app, "inst"));
        Assert.Equal(["game.Lamp", "game.Spot"], app.World.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides)!.Entities["node"].Remove);
    }

    [Fact]
    public async Task WhatOverridesAddedGoesAsAWholeWhateverRequiresWhat()
    {
        var (app, _, instance) = await StartAsync("{}", entry: Entry("""{"add": {"game.Lamp": {"power": 3}, "game.Lit": {}, "game.Spot": {}}}"""));
        await using var running = app;
        Assert.StartsWith("Lamp 3; Lit; Spot", Live(app, "inst"), StringComparison.Ordinal);

        SceneOverrides.Revert(app.World, instance, "node", null, null);
        Assert.Equal("", Live(app, "inst"));

        var node = app.World.FindBySceneId("inst/node")!.Value;
        var snapshot = new SceneOverrides.EditSnapshot(app.World);
        foreach (var component in new[] { Lit, Lamp, Spot }) snapshot.Capture(node, component);
        app.World.Insert(node, Lit);
        Assert.Null(snapshot.Restore());
        Assert.Equal("", Live(app, "inst"));
    }

    private const string LampOn = """{"set": {"game.Lamp": {"power": 2}}, "add": {"game.Lit": {}}}""";

    private static async Task<string> HashAsync(ProtocolClient client) => (await client.WorldHashAsync())!["hash"]!.GetValue<string>();

    private static async Task<JsonArray> ApplyAsync(ProtocolClient client, JsonArray ops) =>
        (JsonArray)(await client.ApplyWorldOpsAsync((JsonArray)ops.DeepClone()))!["inverse"]!.DeepClone();

    [Theory]
    [InlineData("scene.instance_revert_override", """{"target": "node", "component": "game.Lamp"}""", "game.Lamp power 7")]
    [InlineData("scene.instance_revert_override", """{"target": "node", "component": "game.Lit"}""", "game.Lit")]
    [InlineData("scene.instance_set_override", """{"addEntity": {"id": "extra", "components": {}}}""", "game.Spot size 3")]
    public async Task UndoingAnOverrideEditOutlivesARespawnAndIsAConflictOnceSomebodyElseChangedTheSame(string method, string edit, string since)
    {
        var (app, _, instance) = await StartAsync("""{"game.Lamp": {"power": 1}}""", entry: Entry(LampOn));
        await using var running = app;
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        var before = await HashAsync(client);
        async Task<JsonArray> EditOverridesAsync()
        {
            var parameters = Json(edit);
            parameters["entity"] = "inst";
            return (JsonArray)(await client.CallAsync(method, parameters))!["inverse"]!.DeepClone();
        }

        var undo = await EditOverridesAsync();
        var node = app.World.FindBySceneId("inst/node");
        SceneOverrides.RespawnInstance(app.World, instance);
        Assert.NotEqual(node, app.World.FindBySceneId("inst/node"));
        await ApplyAsync(client, undo);
        Assert.Equal(before, await HashAsync(client));

        undo = await EditOverridesAsync();
        await EditAsync(app, client, "inst", since);
        var changed = await HashAsync(client);
        var error = await Assert.ThrowsAsync<IcicleError>(() => ApplyAsync(client, undo));
        Assert.Equal(IcicleErrorCodes.Conflict, error.Code);
        Assert.Equal(changed, await HashAsync(client));

        foreach (var op in undo) op!.AsObject().Remove("expect");
        await ApplyAsync(client, undo);
        Assert.Equal(before, await HashAsync(client));
    }

    [Theory]
    [InlineData("game.Spot size 3")]
    [InlineData("game.Lamp power 5")]
    [InlineData("-game.Lit")]
    public async Task ACopyEditedSinceIsNotUndoneUntilTheEditIs(string edit)
    {
        var (app, _, _) = await StartAsync("""{"game.Lamp": {"power": 1}}""", entry: Entry(LampOn));
        await using var running = app;
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        var before = await HashAsync(client);
        var undoCopy = (JsonArray)(await client.CallAsync("world.duplicate", new JsonObject { ["entity"] = "inst" }))!["inverse"]!.DeepClone();
        app.Step(1.0 / 60.0);

        var undoEdit = (JsonArray)(await EditAsync(app, client, "inst-1", edit))!["inverse"]!.DeepClone();
        var error = await Assert.ThrowsAsync<IcicleError>(() => ApplyAsync(client, undoCopy));
        Assert.Equal(IcicleErrorCodes.Conflict, error.Code);

        await ApplyAsync(client, undoEdit);
        await ApplyAsync(client, undoCopy);
        Assert.Equal(before, await HashAsync(client));
    }
}
