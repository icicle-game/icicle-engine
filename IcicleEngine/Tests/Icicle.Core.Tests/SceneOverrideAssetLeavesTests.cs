using System.Text;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Xunit;

namespace Icicle.Core.Tests;

public sealed class SceneOverrideAssetLeavesTests
{
    private const string Paint = "game.material:assets/paint.material";

    private static (PluginDefinition Plugin, ComponentDefinition Render) MakePlugin(Dictionary<string, string> files)
    {
        var material = AssetKindDefinition.DefineSync(
            "game.material",
            static (bytes, _) => TomlParser.Parse(AssetId.WithoutAssetId(Encoding.UTF8.GetString(bytes))),
            extensions: [".material"],
            inline: static (obj, _) => (JsonObject)obj.DeepClone());
        var render = ComponentDefinition.Define(
            "game.Render",
            ComponentSchema.Create(("mat", FieldSchema.AssetRef("game.material"))));
        var decals = ComponentDefinition.Define(
            "game.Decals",
            ComponentSchema.Create(("mats", FieldSchema.Array(FieldSchema.AssetRef("game.material"), 2))));
        var lazy = ComponentDefinition.Define(
            "game.LazyMat",
            ComponentSchema.Create(("mat", FieldSchema.LazyAssetRef("game.material"))));
        var armor = ComponentDefinition.Define(
            "game.Armor",
            ComponentSchema.Create(("value", FieldSchema.I32.Default(10))));
        var src = MemoryAssetSource.FromText("game.mem", files);
        return (new PluginDefinition("game.leaves", register: [material, render, decals, lazy, armor, src]), render);
    }

    private static Dictionary<string, string> PaintFiles() => new()
    {
        ["assets/paint.material"] = "id = \"am00000001\"\ncolor = \"cyan\"\n",
    };

    private static JsonObject Obj(params (string Key, JsonNode? Value)[] props)
    {
        var obj = new JsonObject();
        foreach (var (k, v) in props) obj[k] = v;
        return obj;
    }

    /// <summary>A set mixing valid leaves with leaves a lenient walk keeps as written, plus a malformed reference when asked.</summary>
    private static SceneOverrideSet MixedSet(bool malformedRef = false) => new(
        versions: new Dictionary<string, int>
        {
            ["game.Render"] = 1,
            ["game.Ghost"] = 1,
            ["game.Decals"] = 1,
            ["game.LazyMat"] = 1,
            ["icicle.SceneOverrides"] = 1,
        },
        entities: new Dictionary<string, SceneEntityOverride>
        {
            ["body"] = new(
                set: new Dictionary<string, JsonNode?>
                {
                    ["game.Render"] = Obj(("mat", Paint)),
                    ["game.Ghost"] = Obj(("foo", 42)),
                    ["game.Decals"] = Obj(("mats", Obj(("1", Paint)))),
                    ["game.LazyMat"] = Obj(("mat", Paint)),
                },
                add: new Dictionary<string, JsonNode?>
                {
                    ["icicle.SceneOverrides"] = Obj(
                        ("versions", Obj(("game.Render", 1), ("game.Ghost", 1), ("game.Armor", 1))),
                        ("entities", Obj(("sub", Obj(("set", Obj(
                            ("game.Render", Obj(("mat", Paint))),
                            ("game.Ghost", Obj(("z", 1)))))))))),
                },
                remove: ["game.Armor"]),
            ["gun"] = new(set: new Dictionary<string, JsonNode?>
            {
                ["icicle.SceneOverrides"] = Obj(("bogus", 1)),
            }),
            ["hat"] = new(set: new Dictionary<string, JsonNode?>
            {
                ["icicle.SceneOverrides"] = Obj(("versions", Obj(("game.Render", 1)))),
            }),
            ["cap"] = new(add: new Dictionary<string, JsonNode?>
            {
                ["icicle.SceneOverrides"] = Obj(("entities", 5)),
            }),
            ["bad"] = new(set: malformedRef
                ? new Dictionary<string, JsonNode?>
                {
                    ["game.Render"] = Obj(("mat", "game.material:../escape")),
                    ["game.Decals"] = Obj(("mats", new JsonArray(7, true))),
                }
                : new Dictionary<string, JsonNode?>
                {
                    ["game.Decals"] = Obj(("mats", new JsonArray(7, true))),
                }),
        },
        removedEntities: ["ghost"],
        addedEntities:
        [
            new SceneAddedEntity("addon", "body", Obj(
                ("game.Render", Obj(("mat", Obj(("color", "red"), ("base", Paint))))),
                ("game.Decals", Obj(("mats", new JsonArray(Paint, "")))),
                ("icicle.SceneOverrides", Obj(("addedEntities", "nope"))))),
        ]);

    [Fact]
    public async Task AStrictWalkThrowsOnANestedSetThatIsNotValid()
    {
        var (plugin, _) = MakePlugin(PaintFiles());
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var comps = SceneOverrides.BuildComponentMap(app.World.Registry);

        var unparsable = new SceneOverrideSet(entities: new Dictionary<string, SceneEntityOverride>
        {
            ["gun"] = new(set: new Dictionary<string, JsonNode?> { ["icicle.SceneOverrides"] = Obj(("bogus", 1)) }),
        });
        var unregistered = new SceneOverrideSet(entities: new Dictionary<string, SceneEntityOverride>
        {
            ["gun"] = new(add: new Dictionary<string, JsonNode?>
            {
                ["icicle.SceneOverrides"] = Obj(("entities", Obj(("sub", Obj(("set", Obj(("game.Ghost", Obj(("z", 1)))))))))),
            }),
        });

        var parseError = Assert.Throws<SceneError>(() =>
            SceneOverrides.WalkAssetLeaves(unparsable, comps, strict: true, "overrides", static (_, _, _) => null));
        Assert.Equal("overrides.entities.gun.set.icicle.SceneOverrides.bogus", parseError.Path);
        var syntaxError = Assert.Throws<SceneError>(() =>
            SceneOverrides.WalkAssetLeaves(unregistered, comps, strict: true, "overrides", static (_, _, _) => null));
        Assert.Equal("overrides.entities.gun.add.icicle.SceneOverrides.entities.sub.set.game.Ghost", syntaxError.Path);
    }

    [Fact]
    public async Task AMalformedReferenceOnAStaleTargetIsRejectedOnWriteAndReportedByInspect()
    {
        var files = PaintFiles();
        files["assets/prop.scene"] = """
            id = "am00000006"
            format = "icicle.scene@1"

            [components]
            "game.Render" = 1

            [[entities]]
            id = "hull"
            [entities.components."game.Render"]
            mat = "game.material:assets/paint.material"
            """;
        var (plugin, _) = MakePlugin(files);
        await using var app = App.Create(new AppOptions(Plugins: [InspectionPlugin.Instance, plugin], Mode: AppMode.Edit));
        await app.StartAsync();
        var prop = app.Assets.Load("icicle.scene:assets/prop.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);
        var instance = app.World.Spawn(CoreComponents.SceneId.Init("inst"), SceneComponents.SceneInstance.Init(("scene", prop)));
        app.Step(1.0 / 60.0);

        // "ghost" is not in the Scene, so planning the instance never decodes its overrides.
        var bad = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Render"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["ghost"] = new(set: new Dictionary<string, JsonNode?> { ["game.Render"] = Obj(("mat", "game.material:../escape")) }),
            });

        var rejected = Assert.Throws<IcicleError>(() =>
            SceneOverrides.SetStructural(app.World, instance, new SceneOverrides.StructuralEdit(Overrides: bad)));
        Assert.Equal(IcicleErrorCodes.InvalidParams, rejected.Code);
        Assert.Equal("overrides.entities.ghost.set.game.Render.mat", rejected.Path);
        Assert.Null(app.World.GetObject<SceneOverrideSet>(instance, SceneComponents.SceneOverrides));

        // Game code can still insert the set directly: Inspect reports it, and reverting its target clears it.
        app.World.Insert(instance, SceneComponents.SceneOverrides.Init(bad));
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        var inspected = await Assert.ThrowsAsync<IcicleError>(() =>
            client.CallAsync("scene.instance_overrides", new JsonObject { ["entity"] = instance.Raw }));
        Assert.Equal(IcicleErrorCodes.InvalidParams, inspected.Code);
        Assert.Equal("overrides.entities.ghost.set.game.Render.mat", inspected.Path);

        var reverted = (JsonObject)(await client.CallAsync("scene.instance_revert_override", new JsonObject
        {
            ["entity"] = instance.Raw,
            ["target"] = "ghost",
        }))!;
        Assert.True(reverted["reverted"]!.GetValue<bool>());
        Assert.False(reverted["hasOverrides"]!.GetValue<bool>());
    }

    [Fact]
    public async Task AStrictWalkRejectsAMalformedReferenceAtItsPathInsideANestedSetAndAComponentValue()
    {
        var (plugin, _) = MakePlugin(PaintFiles());
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var comps = SceneOverrides.BuildComponentMap(app.World.Registry);

        var nested = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["icicle.SceneOverrides"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["body"] = new(add: new Dictionary<string, JsonNode?>
                {
                    ["icicle.SceneOverrides"] = Obj(
                        ("versions", Obj(("game.Render", 1))),
                        ("entities", Obj(("sub", Obj(("set", Obj(("game.Render", Obj(("mat", "game.material:../escape")))))))))),
                }),
            });
        var nestedError = Assert.Throws<SceneError>(() => SceneOverrides.Canonicalize(app.World, nested));
        Assert.Equal("overrides.entities.body.add.icicle.SceneOverrides.entities.sub.set.game.Render.mat", nestedError.Path);

        var valueError = Assert.Throws<SceneError>(() => SceneOverrides.WalkAssetLeaves(
            comps, "game.Decals", Obj(("mats", new JsonArray(Paint, "game.material:../escape"))), strict: true, "entities.hull.game.Decals",
            (_, value, _) => JsonValue.Create(app.Assets.CanonicalRef(value.GetValue<string>()))));
        Assert.Equal("entities.hull.game.Decals.mats[1]", valueError.Path);
    }

    [Fact]
    public async Task ALenientWalkKeepsANestedSetThatIsNotValidAndReplacesEveryOtherLeaf()
    {
        var (plugin, _) = MakePlugin(PaintFiles());
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var comps = SceneOverrides.BuildComponentMap(app.World.Registry);

        var visited = new List<string>();
        var walked = SceneOverrides.WalkAssetLeaves(MixedSet(), comps, strict: false, "overrides", (_, _, path) =>
        {
            visited.Add(path);
            return JsonValue.Create("game.material:x");
        });

        Assert.Equal(
            [
                "entities.bad.set.game.Decals.mats[0]",
                "entities.bad.set.game.Decals.mats[1]",
                "entities.body.set.game.Decals.mats[1]",
                "entities.body.set.game.LazyMat.mat",
                "entities.body.set.game.Render.mat",
                "entities.sub.set.game.Render.mat",
                "addedEntities[0].components.game.Decals.mats[0]",
                "addedEntities[0].components.game.Decals.mats[1]",
                "addedEntities[0].components.game.Render.mat",
            ],
            visited);
        Assert.Equal("""{"bogus":1}""", JsonUtil.ToCompactJson(walked.Entities["gun"].Set["icicle.SceneOverrides"]));
        Assert.Equal("""{"entities":5}""", JsonUtil.ToCompactJson(walked.Entities["cap"].Add["icicle.SceneOverrides"]));
        Assert.Equal("""{"foo":42}""", JsonUtil.ToCompactJson(walked.Entities["body"].Set["game.Ghost"]));
        Assert.Equal(
            """{"entities":{"sub":{"set":{"game.Ghost":{"z":1},"game.Render":{"mat":"game.material:x"}}}},"versions":{"game.Ghost":1,"game.Render":1}}""",
            JsonUtil.ToCompactJson(walked.Entities["body"].Add["icicle.SceneOverrides"]));
        Assert.Equal(
            """{"game.Decals":{"mats":["game.material:x","game.material:x"]},"game.Render":{"mat":"game.material:x"},"icicle.SceneOverrides":{"addedEntities":"nope"}}""",
            JsonUtil.ToCompactJson(walked.AddedEntities[0].Components));
    }

    [Fact]
    public async Task WorldHashBytesOfOverridesWithValidAndInvalidLeavesArePinned()
    {
        var (plugin, _) = MakePlugin(PaintFiles());
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();

        var mixed = MixedSet(malformedRef: true);
        Assert.Equal(
            """{"versions":{"game.Decals":1,"game.Ghost":1,"game.LazyMat":1,"game.Render":1,"icicle.SceneOverrides":1},"entities":{"bad":{"set":{"game.Decals":{"mats":["",""]},"game.Render":{"mat":"game.material:../escape"}}},"body":{"set":{"game.Decals":{"mats":{"1":"game.material:am00000001"}},"game.Ghost":{"foo":42},"game.LazyMat":{"mat":"game.material:am00000001"},"game.Render":{"mat":"game.material:am00000001"}},"add":{"icicle.SceneOverrides":{"entities":{"sub":{"set":{"game.Ghost":{"z":1},"game.Render":{"mat":"game.material:am00000001"}}}},"versions":{"game.Ghost":1,"game.Render":1}}},"remove":["game.Armor"]},"cap":{"add":{"icicle.SceneOverrides":{"entities":5}}},"gun":{"set":{"icicle.SceneOverrides":{"bogus":1}}}},"removedEntities":["ghost"],"addedEntities":[{"id":"addon","parent":"body","components":{"game.Decals":{"mats":["game.material:am00000001",""]},"game.Render":{"mat":{"base":"game.material:am00000001","color":"red"}},"icicle.SceneOverrides":{"addedEntities":"nope"}}}]}""",
            JsonUtil.ToCompactJson(SceneOverrides.ToCanonicalJsonForHash(mixed, app.Assets)));

        app.World.Spawn(CoreComponents.SceneId.Init("holder"), SceneComponents.SceneOverrides.Init(mixed));
        var detail = SceneCodec.GetWorldDetail(app.World, app.Assets.ResolveCanonicalForHash);
        Assert.Equal("ca1d1c8531cf7c46", detail.Entities.Single(static e => e.Id == "holder").Hash);
    }

    [Fact]
    public async Task ReferrersOfOverrideAssetsNameTheFieldInsideTheSetThatHoldsIt()
    {
        var (plugin, _) = MakePlugin(PaintFiles());
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var paint = app.Assets.Load(Paint);
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var holder = app.World.Spawn(CoreComponents.SceneId.Init("holder"), SceneComponents.SceneOverrides.Init(MixedSet()));

        var fields = AssetReferrers.GetReferrers(app.World, paint)
            .Where(r => r.Entity == holder)
            .Select(static r => r.Field!)
            .ToArray();
        Assert.Equal(
            [
                "entities.body.set.game.Decals.mats[1]",
                "entities.body.set.game.Render.mat",
                "entities.sub.set.game.Render.mat",
                "addedEntities[0].components.game.Decals.mats[0]",
            ],
            fields);
    }

    [Fact]
    public async Task ReferrersSkipAMalformedReferenceAtTopLevelAsInsideANestedSet()
    {
        var (plugin, _) = MakePlugin(PaintFiles());
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();
        var paint = app.Assets.Load(Paint);
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var set = new SceneOverrideSet(
            versions: new Dictionary<string, int> { ["game.Render"] = 1, ["game.Decals"] = 1, ["icicle.SceneOverrides"] = 1 },
            entities: new Dictionary<string, SceneEntityOverride>
            {
                ["bad"] = new(set: new Dictionary<string, JsonNode?>
                {
                    ["game.Render"] = Obj(("mat", "game.material:../escape")),
                    ["game.Decals"] = Obj(("mats", new JsonArray("game.material:../escape", Paint))),
                }),
                ["body"] = new(
                    set: new Dictionary<string, JsonNode?> { ["game.Render"] = Obj(("mat", Paint)) },
                    add: new Dictionary<string, JsonNode?>
                    {
                        ["icicle.SceneOverrides"] = Obj(
                            ("versions", Obj(("game.Render", 1))),
                            ("entities", Obj(("sub", Obj(("set", Obj(("game.Render", Obj(("mat", "game.material:../escape")))))))))),
                    }),
            });
        var holder = app.World.Spawn(CoreComponents.SceneId.Init("holder"), SceneComponents.SceneOverrides.Init(set));

        var fields = AssetReferrers.GetReferrers(app.World, paint)
            .Where(r => r.Entity == holder)
            .Select(static r => r.Field!)
            .ToArray();
        Assert.Equal(["entities.bad.set.game.Decals.mats[1]", "entities.body.set.game.Render.mat"], fields);
    }

    [Fact]
    public async Task LoadingASceneLoadsTheAssetsItsOverridesReferenceButNotLazyOnes()
    {
        var files = PaintFiles();
        files["assets/nested.material"] = "id = \"am00000002\"\ncolor = \"red\"\n";
        files["assets/listed.material"] = "id = \"am00000003\"\ncolor = \"blue\"\n";
        files["assets/lazy.material"] = "id = \"am00000004\"\ncolor = \"gray\"\n";
        files["assets/holder.scene"] = """
            id = "am00000005"
            format = "icicle.scene@1"

            [components]
            "icicle.SceneOverrides" = 1

            [[entities]]
            id = "holder"

            [entities.components."icicle.SceneOverrides".entities.body.set."game.LazyMat"]
            mat = "game.material:assets/lazy.material"

            [entities.components."icicle.SceneOverrides".entities.body.add."icicle.SceneOverrides".entities.sub.set."game.Render"]
            mat = "game.material:assets/nested.material"

            [[entities.components."icicle.SceneOverrides".addedEntities]]
            id = "addon"

            [entities.components."icicle.SceneOverrides".addedEntities.components."game.Decals"]
            mats = ["", "game.material:assets/listed.material"]
            """;
        var (plugin, _) = MakePlugin(files);
        await using var app = App.Create(new AppOptions(Plugins: [plugin]));
        await app.StartAsync();

        var scene = app.Assets.Load("icicle.scene:assets/holder.scene");
        await app.Assets.SettledAsync();
        app.Step(1.0 / 60.0);

        var deps = app.Assets.DependsOn(scene);
        Assert.Contains(app.Assets.Lookup("game.material:assets/nested.material")!.Value, deps);
        Assert.Contains(app.Assets.Lookup("game.material:assets/listed.material")!.Value, deps);
        Assert.Null(app.Assets.Lookup("game.material:assets/lazy.material"));
    }
}
