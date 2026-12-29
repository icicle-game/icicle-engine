using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

/// <summary>What Core's Inspection Methods make of their params.</summary>
public sealed class InspectionParamsTests
{
    private const string Clip = "icicle.animationClip:wave.anim";
    private const string Rig = "icicle.scene:rig.scene";
    private const int Hero = 0, Actor = 1, District = 2;
    private static readonly uint Face = AnimationCodec.TargetId("Rig/Face");

    private static readonly MessageDefinition Ping = MessageDefinition.Define("test.Ping", ComponentSchema.Create(("count", FieldSchema.U32), ("at", FieldSchema.Vec3f)));

    /// <summary>An App with what every method needs: a VRM Scene Instance, an Entity that moves and is a Volume, and a SubScene.</summary>
    private static async Task<App> NewAppAsync()
    {
        var files = MemoryAssetSource.FromText("test.files", new Dictionary<string, string>
        {
            ["wave.anim"] = $"duration = 2\n[[channels]]\ntarget = {Face}\npath = \"translation\"\ntimes = [0, 2]\nvalues = [0, 0, 0, 2, 4, 6]\n",
            ["hero.vrm"] = """
                {"nodes":["Rig/Face"],"VRMC_vrm":{"humanoid":{"humanBones":{}},"expressions":{"preset":{"happy":{"morphTargetBinds":[{"node":0,"index":0,"weight":1}]}}}}}
                """,
            ["rig.scene"] = $"""
                format = "icicle.scene@1"
                [components]
                "icicle.AnimationTarget" = 1
                "icicle.MorphWeights" = 1
                "icicle.Transform" = 1
                [[entities]]
                id = "face"
                [entities.components."icicle.AnimationTarget"]
                id = {Face}
                [entities.components."icicle.MorphWeights"]
                [entities.components."icicle.Transform"]
                """,
            ["hero.animgraph"] = """
                format = "icicle.animationGraph@1"
                defaultState = "idle"
                [[parameters]]
                name = "speed"
                type = "float"
                [[states]]
                name = "idle"
                clip = "wave.anim"
                """,
        });
        var app = App.Create(new AppOptions(Mode: AppMode.Edit, Plugins:
        [
            TransformPlugin.Instance, InputPlugin.Instance, StoragePlugin.Instance, VolumePlugin.Instance, AnimationPlugin.Instance,
            VrmPlugin.Instance, WorldStreamingPlugin.Instance, InspectionPlugin.Instance, new PluginDefinition("test.assets", register: [files, Ping]),
        ]));
        await app.StartAsync();
        Entity[] spawned =
        [
            app.World.Spawn(
                CoreComponents.SceneId.Init("hero"), CoreComponents.Transform.Init(),
                SceneComponents.SceneInstance.Init(("scene", app.Assets.Load(Rig))),
                VrmComponents.Model.Init(("vrm", app.Assets.Load("icicle.vrm:hero.vrm")))),
            app.World.Spawn(
                CoreComponents.SceneId.Init("actor"), CoreComponents.Transform.Init(), VolumeComponents.Volume.Init(),
                AnimationComponents.AnimationPlayer.Init(),
                AnimationComponents.AnimationController.Init(("graph", app.Assets.Load($"{AnimationGraphCodec.KindId}:hero.animgraph")))),
            app.World.Spawn(CoreComponents.SceneId.Init("district"), WorldStreamingComponents.SubScene.Init()),
        ];
        Assert.Equal([Hero, Actor, District], spawned.Select(static e => (int)e.Raw));
        app.Assets.Load(Clip);
        await app.Assets.SettledAsync();
        app.Step(0);
        app.Step(0);
        app.World.Messages.Write(Ping, new Dictionary<string, object?> { ["count"] = 1u });
        return app;
    }

    private static JsonObject Transform(params int[] translation) => new()
    {
        ["icicle.Transform"] = new JsonObject { ["translation"] = new JsonArray([.. translation.Select(static v => (JsonNode)v)]) },
    };

    private static readonly Dictionary<string, JsonObject> Samples = new()
    {
        ["app.step"] = new() { ["frames"] = 2, ["dt"] = 1, ["hash"] = true },
        ["perf.profiles"] = new() { ["since"] = 1, ["limit"] = 2 },
        ["log.read"] = new() { ["since"] = 0, ["limit"] = 1 },
        ["screen.print"] = new() { ["text"] = "hi", ["duration"] = 2, ["color"] = new JsonArray(1, 0, 1) },
        ["world.get_components"] = new() { ["entity"] = Actor },
        ["world.entity"] = new() { ["entity"] = Actor },
        ["world.query"] = new() { ["cursor"] = 1, ["limit"] = 2 },
        ["world.read_messages"] = new() { ["message"] = Ping.Id, ["since"] = 0, ["limit"] = 1 },
        ["world.write_messages"] = new() { ["message"] = Ping.Id, ["values"] = new JsonArray(new JsonObject { ["count"] = 3, ["at"] = new JsonArray(1, 2, 3) }) },
        ["world.apply"] = new() { ["ops"] = new JsonArray(new JsonObject { ["op"] = "mutate", ["entity"] = Actor, ["components"] = Transform(1, 2, 3) }) },
        ["world.spawn_entity"] = new() { ["components"] = Transform(1, 2, 3) },
        ["world.despawn_entity"] = new() { ["entity"] = Actor },
        ["world.insert_components"] = new() { ["entity"] = Actor, ["components"] = Transform(1, 2, 3) },
        ["world.remove_components"] = new() { ["entity"] = Actor, ["components"] = new JsonArray("icicle.AnimationController") },
        ["world.mutate_components"] = new() { ["entity"] = Actor, ["components"] = Transform(1, 2, 3), ["expect"] = Transform(0, 0, 0) },
        ["world.reparent_entity"] = new() { ["entity"] = District, ["parent"] = Actor },
        ["world.duplicate"] = new() { ["entity"] = Actor },
        ["world.insert_resources"] = new() { ["resources"] = new JsonObject { ["icicle.FixedTime"] = new JsonObject { ["step"] = 1, ["maxSteps"] = 3 } } },
        ["scene.load"] = new()
        {
            ["mode"] = "replace",
            ["scene"] = new JsonObject
            {
                ["format"] = SceneDocument.CurrentFormat,
                ["components"] = new JsonObject { ["icicle.Transform"] = 1 },
                ["entities"] = new JsonArray(new JsonObject { ["id"] = "one", ["components"] = Transform(1, 2, 3) }),
            },
        },
        ["scene.copy_components"] = new() { ["entity"] = Actor },
        ["scene.paste_components"] = new()
        {
            ["entities"] = new JsonArray(Actor, District),
            ["text"] = "format = \"icicle.components@1\"\n[components.\"icicle.Transform\"]\ntranslation = [1, 2, 3]\n[versions]\n\"icicle.Transform\" = 1\n",
        },
        ["scene.instance_overrides"] = new() { ["entity"] = Hero },
        ["scene.instance_revert_override"] = new() { ["entity"] = Hero },
        ["scene.instance_set_override"] = new() { ["entity"] = Hero, ["addEntity"] = new JsonObject { ["id"] = "hat", ["components"] = Transform(1, 2, 3) } },
        ["scene.instance_apply_to_source"] = new() { ["entity"] = Hero },
        ["scene.streaming_status"] = new() { ["entity"] = District },
        ["scene.streaming_pin"] = new() { ["entity"] = District, ["pin"] = true },
        ["asset.changes"] = new() { ["since"] = 1 },
        ["asset.file_changes"] = new() { ["since"] = 0 },
        ["input.send"] = new() { ["events"] = new JsonArray(new JsonObject { ["kind"] = "pointer", ["phase"] = "down", ["x"] = 3, ["y"] = 4, ["button"] = 1 }) },
        ["input.bind"] = new()
        {
            ["action"] = "fire",
            ["bindings"] = new JsonArray(
                new JsonObject { ["kind"] = "mouseButton", ["button"] = 1, ["scale"] = 2 },
                new JsonObject { ["kind"] = "gamepadAxis", ["axis"] = 1, ["gamepadId"] = 0, ["deadzone"] = 0 }),
        },
        ["volume.query_point"] = new() { ["point"] = new JsonArray(0, 1, 0), ["channelMask"] = 1 },
        ["volume.overlaps"] = new() { ["volume"] = Actor, ["target"] = Hero },
        ["volume.evaluate"] = new() { ["entity"] = Actor, ["point"] = new JsonArray(0, 1, 0) },
        ["animation.preview"] = new() { ["entity"] = Hero, ["clip"] = Clip, ["time"] = 1 },
        ["animation.preview_state"] = new() { ["entity"] = Hero },
        ["animation.clip_channels"] = new() { ["clip"] = Clip, ["at"] = 1 },
        ["animation.assign_clip"] = new() { ["entity"] = Actor, ["clip"] = Clip },
        ["animation.find_player"] = new() { ["entity"] = Actor },
        ["animation.controller_set_param"] = new() { ["entity"] = Actor, ["name"] = "speed", ["value"] = 2 },
        ["animation.controller_state"] = new() { ["entity"] = Actor },
        ["vrm.preview_expressions"] = new() { ["entity"] = Hero, ["weights"] = new JsonObject { ["happy"] = 1 } },
        ["vrm.expression_state"] = new() { ["entity"] = Hero },
    };

    [Fact]
    public Task EveryCoreMethodGivesOneAnswerForEveryFormOfANumber() => ParamForms.AssertOneAnswerAsync(NewAppAsync, Samples);

    [Fact]
    public async Task ANumberAMethodCannotHoldIsRefusedByItsKey()
    {
        await using var app = await NewAppAsync();
        var client = new ProtocolClient(app.Inspection!.CreateHandler());
        async Task RefusedAsync(string method, JsonObject parameters, string path)
        {
            var error = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync(method, parameters));
            Assert.Equal((IcicleErrorCodes.InvalidParams, path), (error.Code, error.Path));
        }

        await RefusedAsync("app.step", new() { ["frames"] = 1L << 32 }, "frames");
        await RefusedAsync("perf.profiles", new() { ["limit"] = 1L << 32 }, "limit");
        await RefusedAsync("log.read", new() { ["limit"] = 1L << 32 }, "limit");
        await RefusedAsync("volume.query_point", new() { ["point"] = new JsonArray(0, 0, 0), ["channelMask"] = 1L << 32 }, "channelMask");
    }

    [Fact]
    public async Task DiscoverShowsTheValueAParamHasWhenItIsLeftOut()
    {
        await using var app = await NewAppAsync();
        var doc = app.Inspection!.BuildOpenRpcDocument();
        string? Default(string method, string param) => doc["methods"]!.AsArray().Single(m => m!["name"]!.GetValue<string>() == method)!["params"]!
            .AsArray().Single(p => p!["name"]!.GetValue<string>() == param)!["schema"]!["default"]?.ToJsonString();

        Assert.Equal("1", Default("app.step", "frames"));
        Assert.Equal("300", Default("perf.profiles", "limit"));
        Assert.Equal("100", Default("world.query", "limit"));
        Assert.Equal("false", Default("world.query", "names"));
        Assert.Equal("\"additive\"", Default("scene.load", "mode"));
        Assert.Equal("\"json\"", Default("asset.read", "encoding"));
        Assert.Equal("true", Default("volume.query_point", "includeUnbound"));
    }

    [Theory]
    [InlineData("seed", "-1")]
    [InlineData("seed", "1.5")]
    [InlineData("seed", "4294967296")]
    [InlineData("seed", "\"7\"")]
    [InlineData("seed", "null")]
    [InlineData("fixedStep", "\"fast\"")]
    [InlineData("fixedStep", "-0.1")]
    [InlineData("fixedStep", "1e300")]
    [InlineData("maxFixedSteps", "true")]
    [InlineData("sede", "1")]
    public void AnAppConfigValueThatIsNoneIsRefusedByItsKey(string key, string value)
    {
        var options = new AppOptions(Plugins: [], Configure: new Dictionary<string, JsonObject> { ["icicle.app"] = new() { [key] = JsonNode.Parse(value) } });
        var issue = Assert.Single(Assert.Throws<AppBuildError>(() => App.Create(options)).Issues);
        Assert.Equal(("plugin/config-invalid", "icicle.app"), (issue.Code, issue.EntryId));
        Assert.StartsWith($"Config of Plugin \"icicle.app\" is wrong: \"{key}\" ", issue.Message);
    }

    [Fact]
    public async Task AnAppConfigNumberCountsInEveryForm()
    {
        await using var app = App.Create(new AppOptions(Plugins: [], Configure: new Dictionary<string, JsonObject>
        {
            ["icicle.app"] = new() { ["seed"] = JsonNode.Parse("4e9"), ["fixedStep"] = 1L, ["maxFixedSteps"] = JsonNode.Parse("2.0") },
        }));
        Assert.Equal(4_000_000_000u, app.Seed);
        var fixedTime = app.World.GetResource(CoreResources.FixedTime);
        Assert.Equal((1f, 2u), (fixedTime.Step, fixedTime.MaxSteps));
    }

    [Theory]
    [InlineData("1.0", 1)]
    [InlineData("2e0", 2)]
    [InlineData("4294967296", null)]
    public void ARunScriptFrameIsAWholeNumberInAnyForm(string frame, int? read)
    {
        var doc = JsonNode.Parse($$"""{"format":"{{RunScript.CurrentFormat}}","steps":[{"frame":{{frame}},"call":"app.info"}]}""")!.AsObject();
        if (read is { } expected) Assert.Equal(expected, Assert.Single(RunScriptCodec.FromJson(doc).Steps).Frame);
        else Assert.Equal((IcicleErrorCodes.InvalidScript, "steps[0].frame"), Assert.Throws<IcicleError>(() => RunScriptCodec.FromJson(doc)) is var e ? (e.Code, e.Path) : default);
    }
}
