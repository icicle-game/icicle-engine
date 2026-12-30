using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Vrm;

namespace Icicle.Animation.Tests;

/// <summary>Reading Animation Clips and posing a Scene Instance with them and with VRM Expressions, over the Inspection Protocol.</summary>
public sealed class AnimationPreviewTests
{
    private const string Wave = "icicle.animationClip:w111111111";
    private static readonly uint Bone = AnimationCodec.TargetId("Rig/Bone");
    private static readonly uint Face = AnimationCodec.TargetId("Rig/Face");

    private static readonly string WaveToml = $$"""
        id = "w111111111"
        duration = 1.5

        [targetPaths]
        {{Bone}} = "Rig/Bone"

        [[channels]]
        target = {{Bone}}
        path = "translation"
        interpolation = "linear"
        times = [0.1, 1.1]
        values = [0, 0, 0, 10, 20, 30]

        [[channels]]
        target = {{Bone}}
        path = "scale"
        interpolation = "step"
        times = [0, 0.1, 0.7]
        values = [1, 1, 1, 2, 2, 2, 3, 3, 3]

        [[events]]
        time = 0.3
        name = "clap"
        payload = "left"
        value = 0.8
        """;

    private static readonly JsonObject Avatar = new()
    {
        ["nodes"] = new JsonArray("Rig/Face"),
        ["VRMC_vrm"] = new JsonObject
        {
            ["humanoid"] = new JsonObject { ["humanBones"] = new JsonObject() },
            ["expressions"] = new JsonObject
            {
                ["preset"] = new JsonObject
                {
                    ["happy"] = new JsonObject
                    {
                        ["overrideBlink"] = "blend",
                        ["morphTargetBinds"] = new JsonArray(new JsonObject { ["node"] = 0, ["index"] = 0, ["weight"] = 1.0 }),
                    },
                    ["blink"] = new JsonObject
                    {
                        ["morphTargetBinds"] = new JsonArray(new JsonObject { ["node"] = 0, ["index"] = 1, ["weight"] = 1.0 }),
                    },
                },
            },
        },
    };

    /// <summary>An App with Scene Instance <c>hero</c>, a VRM root, whose Scene has a bone and a face; no Step has run yet.</summary>
    private static async Task<(App App, ProtocolClient Client, Entity Hero, List<JsonObject> Pushed)> StartAsync(AppMode mode = AppMode.Edit)
    {
        var files = MemoryAssetSource.FromText("test.files", new Dictionary<string, string>
        {
            ["wave.anim"] = WaveToml,
            ["other.anim"] = "duration = 1\n[[channels]]\ntarget = 7\npath = \"translation\"\ntimes = [0]\nvalues = [0, 0, 0]\n",
            ["torn.anim"] = "duration = ",
            ["hero.vrm"] = Avatar.ToJsonString(),
            ["rig.scene"] = $$"""
                format = "icicle.scene@1"

                [components]
                "icicle.AnimationTarget" = 1
                "icicle.MorphWeights" = 1
                "icicle.Transform" = 1

                [[entities]]
                id = "bone"
                [entities.components."icicle.AnimationTarget"]
                id = {{Bone}}
                [entities.components."icicle.Transform"]
                translation = [1, 2, 3]

                [[entities]]
                id = "face"
                [entities.components."icicle.AnimationTarget"]
                id = {{Face}}
                [entities.components."icicle.MorphWeights"]
                """,
        });
        var app = App.Create(new AppOptions(Mode: mode, Plugins:
        [
            TransformPlugin.Instance, AnimationPlugin.Instance, VrmPlugin.Instance, InspectionPlugin.Instance,
            new PluginDefinition("test.assets", register: [files]),
        ]));
        await app.StartAsync();
        var hero = app.World.Spawn(
            CoreComponents.SceneId.Init("hero"), CoreComponents.Transform.Init(),
            SceneComponents.SceneInstance.Init(("scene", app.Assets.Load("icicle.scene:rig.scene"))),
            VrmComponents.Model.Init(("vrm", app.Assets.Load("icicle.vrm:hero.vrm"))));
        var pushed = new List<JsonObject>();
        var client = new ProtocolClient(app.Inspection.CreateHandler(new InspectionServeOptions(
            Notify: push => pushed.Add(JsonNode.Parse(push)!["params"]!["result"]!.AsObject()))));
        return (app, client, hero, pushed);
    }

    private static async Task<JsonObject> CallAsync(ProtocolClient client, string method, JsonObject args) =>
        (await client.CallAsync(method, args))!.AsObject();

    private static async Task SettleAsync(App app)
    {
        await app.Assets.SettledAsync();
        app.Step(0);
        app.Step(0);
    }

    private static async Task<IcicleError> RefusedAsync(ProtocolClient client, string method, JsonObject args, string code, string path)
    {
        var err = await Assert.ThrowsAsync<IcicleError>(() => client.CallAsync(method, args));
        Assert.Equal(code, err.Code);
        Assert.Equal(path, err.Path);
        return err;
    }

    private static JsonObject Pose(string entity = "hero", string clip = Wave, double time = 0.6) =>
        new() { ["entity"] = entity, ["clip"] = clip, ["time"] = time };

    private static float[] Translation(App app, Entity hero) =>
        (float[])app.World.Get(app.World.Children(hero)[0], CoreComponents.Transform)!["translation"]!;

    private static float[] Morphs(App app, Entity hero) =>
        AnimationCodec.ToFloatArray(app.World.Get(app.World.Children(hero)[1], RigComponents.MorphWeights)!["weights"]!)[..2];

    [Theory]
    [InlineData(AppMode.Play)]
    [InlineData(AppMode.Edit)]
    public async Task AnAnimatedValueStaysWithinTheBoundsOfItsField(AppMode mode)
    {
        var glow = ComponentDefinition.Define("test.Glow", ComponentSchema.Create(
            ("level", FieldSchema.F32.Default(1f).Bounds(0.5, 4).Animatable()),
            ("tint", FieldSchema.Vec3f.Bounds(0, 1).Animatable())));
        var files = MemoryAssetSource.FromText("test.files", new Dictionary<string, string>
        {
            ["glow.anim"] = $$"""
                duration = 1
                [[channels]]
                target = {{Bone}}
                path = "test.Glow.level"
                interpolation = "linear"
                times = [0, 1]
                values = [0, 10]
                [[channels]]
                target = {{Bone}}
                path = "test.Glow.tint"
                interpolation = "step"
                times = [0]
                values = [2, -1, 0.25]
                """,
            ["rig.scene"] = $$"""
                format = "icicle.scene@1"
                [components]
                "test.Glow" = 1
                "icicle.AnimationTarget" = 1
                "icicle.Transform" = 1
                [[entities]]
                id = "bone"
                [entities.components."test.Glow"]
                [entities.components."icicle.AnimationTarget"]
                id = {{Bone}}
                [entities.components."icicle.Transform"]
                """,
        });
        await using var app = App.Create(new AppOptions(Mode: mode, Plugins:
        [
            TransformPlugin.Instance, AnimationPlugin.Instance, InspectionPlugin.Instance,
            new PluginDefinition("test.glow", register: [files, glow]),
        ]));
        await app.StartAsync();
        var clip = app.Assets.Load("icicle.animationClip:glow.anim");
        var hero = app.World.Spawn(
            CoreComponents.SceneId.Init("hero"), CoreComponents.Transform.Init(), AnimationComponents.AnimationPlayer.Init(),
            SceneComponents.SceneInstance.Init(("scene", app.Assets.Load("icicle.scene:rig.scene"))));
        await SettleAsync(app);
        await SettleAsync(app);
        if (mode == AppMode.Play) AnimationCodec.Play(app.World, hero, clip, slot: 0, mode: "once", speed: 1f, weight: 1f);

        var client = new ProtocolClient(app.Inspection.CreateHandler());
        foreach (var (step, time, level) in new[] { (0.0, 0.0, 0.5f), (0.25, 0.25, 2.5f), (0.75, 1.0, 4f) })
        {
            if (mode == AppMode.Play) app.Step(step);
            else await CallAsync(client, "animation.preview", Pose(clip: "icicle.animationClip:glow.anim", time: time));
            var shown = app.World.Get(app.World.Children(hero)[0], glow)!;
            Assert.Equal(level, shown["level"]);
            Assert.Equal([1f, 0f, 0.25f], (float[])shown["tint"]!);
        }
    }

    [Fact]
    public async Task AClipIsReadAsItsFileHoldsIt()
    {
        var (app, client, _, _) = await StartAsync();
        await using var __ = app;
        app.Assets.Load(Wave);
        await SettleAsync(app);

        var read = await CallAsync(client, "animation.clip_channels", new() { ["clip"] = "icicle.animationClip:wave.anim", ["at"] = 0.6 });

        Assert.Equal(Wave, read["clip"]!.GetValue<string>());
        Assert.Equal(
            $$"""[{"target":{{Bone}},"path":"scale","interpolation":"step","times":[0,0.1,0.7],"values":[1,1,1,2,2,2,3,3,3],"value":[2,2,2]},{"target":{{Bone}},"path":"translation","interpolation":"linear","times":[0.1,1.1],"values":[0,0,0,10,20,30],"value":[5,10,15]}]""",
            read["channels"]!.ToJsonString());
        // What the read gives is a .anim document: written as one, it is the same clip.
        var channels = read["channels"]!.AsArray();
        foreach (var channel in channels) channel!.AsObject().Remove("value");
        var file = TomlParser.Parse(WaveToml);
        Assert.Equal(1.5, read["duration"]!.GetValue<double>());
        Assert.True(JsonNode.DeepEquals(file["targetPaths"], read["targetPaths"]), read["targetPaths"]?.ToJsonString());
        Assert.True(JsonNode.DeepEquals(file["events"], read["events"]), read["events"]?.ToJsonString());
        Assert.False((await CallAsync(client, "animation.clip_channels", new() { ["clip"] = Wave }))["channels"]![0]!.AsObject().ContainsKey("value"));

        var keys = await CallAsync(client, "animation.clip_keys", new() { ["clip"] = Wave });
        Assert.Equal(
            $$"""{"clip":"{{Wave}}","duration":1.5,"targets":[{"target":{{Bone}},"targetPath":"Rig/Bone","paths":["scale","translation"],"times":[0,0.1,0.7,1.1]}]}""",
            keys.ToJsonString());
    }

    [Fact]
    public async Task APreviewAsksForItsClipAndWaitsForItAndForTheSceneInstance()
    {
        var (app, client, hero, _) = await StartAsync();
        await using var __ = app;

        await RefusedAsync(client, "animation.preview", Pose(), IcicleErrorCodes.BadState, "entity");
        await SettleAsync(app);
        Assert.Contains("loading", (await RefusedAsync(client, "animation.preview", Pose(), IcicleErrorCodes.BadState, "clip")).Message, StringComparison.Ordinal);
        await SettleAsync(app);
        var posed = await CallAsync(client, "animation.preview", Pose(clip: "icicle.animationClip:wave.anim"));

        Assert.Equal((Wave, 0.6, 1.5), (posed["clip"]!.GetValue<string>(), posed["time"]!.GetValue<double>(), posed["duration"]!.GetValue<double>()));
        Assert.Equal([5f, 10f, 15f], Translation(app, hero));
        Assert.Equal(1.5, (await CallAsync(client, "animation.preview", Pose(time: 9)))["time"]!.GetValue<double>());
        Assert.Equal([10f, 20f, 30f], Translation(app, hero));
    }

    [Fact]
    public async Task ARefusedPreviewLeavesThePoseBefore()
    {
        var (app, client, hero, _) = await StartAsync();
        await using var __ = app;
        app.World.Spawn(CoreComponents.SceneId.Init("crate"), CoreComponents.Transform.Init());
        foreach (var clip in new[] { Wave, "icicle.animationClip:other.anim", "icicle.animationClip:torn.anim" }) app.Assets.Load(clip);
        await SettleAsync(app);
        await CallAsync(client, "animation.preview", Pose());

        await RefusedAsync(client, "animation.preview", Pose(entity: "crate"), IcicleErrorCodes.InvalidParams, "entity");
        await RefusedAsync(client, "animation.preview", Pose(clip: "icicle.animationClip:other.anim"), IcicleErrorCodes.InvalidParams, "clip");
        await RefusedAsync(client, "animation.preview", Pose(clip: "icicle.scene:rig.scene"), IcicleErrorCodes.InvalidParams, "clip");
        Assert.Contains("failed", (await RefusedAsync(client, "animation.preview", Pose(clip: "icicle.animationClip:torn.anim"), IcicleErrorCodes.BadState, "clip")).Message, StringComparison.Ordinal);

        Assert.Equal([5f, 10f, 15f], Translation(app, hero));
    }

    [Fact]
    public async Task EndingAPreviewPutsBackOnlyWhatNothingElseWrote()
    {
        var (app, client, hero, _) = await StartAsync();
        await using var __ = app;
        app.Assets.Load(Wave);
        await SettleAsync(app);
        await CallAsync(client, "animation.preview", Pose());
        app.World.Insert(app.World.Children(hero)[0], CoreComponents.Transform.Init(("translation", new[] { 99f, 10f, 15f })));

        await client.CallAsync("animation.clear_preview");
        Assert.Equal([99f, 2f, 3f], Translation(app, hero));

        // A preview whose targets are gone ends on the next Step.
        await CallAsync(client, "animation.preview", Pose());
        app.World.Despawn(app.World.Children(hero)[0]);
        app.Step(0);
        Assert.Null(PosePreview.GetCurrent(app.World));
    }

    [Fact]
    public async Task SubscribersHearOfAPreviewThatStartsMovesAndEnds()
    {
        var (app, client, hero, pushed) = await StartAsync();
        await using var __ = app;
        app.Assets.Load(Wave);
        var subscribed = await CallAsync(client, "rpc.subscribe", new()
        {
            ["method"] = "animation.preview_state", ["params"] = new JsonObject { ["entity"] = "hero" },
        });
        string Last() => pushed[^1]["updates"]!.ToJsonString();
        Assert.Equal(
            $$$"""[{"preview":null,"instance":{"entity":{{{hero.Raw}}},"state":"loading"}}]""", subscribed["initial"]!["updates"]!.ToJsonString());

        await SettleAsync(app);
        Assert.Equal($$$"""[{"preview":null,"instance":{"entity":{{{hero.Raw}}},"state":"ready"}}]""", Last());
        await CallAsync(client, "animation.preview", Pose());
        app.Step(0);
        Assert.Equal(
            $$$"""[{"preview":{"entity":{{{hero.Raw}}},"clip":"{{{Wave}}}","time":0.6,"duration":1.5},"instance":{"entity":{{{hero.Raw}}},"state":"ready"}}]""", Last());

        // The same pose again is no news.
        var told = pushed.Count;
        await CallAsync(client, "animation.preview", Pose());
        app.Step(0);
        Assert.Equal(told, pushed.Count);

        await client.CallAsync("animation.clear_preview");
        app.Step(0);
        Assert.Equal(told + 1, pushed.Count);
        Assert.Equal($$$"""[{"preview":null,"instance":{"entity":{{{hero.Raw}}},"state":"ready"}}]""", Last());
    }

    [Fact]
    public async Task ExpressionsArePreviewedByNameOverThePose()
    {
        var (app, client, hero, _) = await StartAsync();
        await using var __ = app;
        app.Assets.Load(Wave);
        JsonObject Weights(params (string Name, double Weight)[] weights) =>
            new() { ["entity"] = "hero", ["weights"] = new JsonObject(weights.Select(static w => KeyValuePair.Create(w.Name, (JsonNode?)w.Weight))) };
        string Of(JsonNode state, string name) => state["expressions"]!.AsArray().Single(e => e!["name"]!.GetValue<string>() == name)!.ToJsonString();

        await RefusedAsync(client, "vrm.preview_expressions", Weights(("happy", 1)), IcicleErrorCodes.BadState, "entity");
        await SettleAsync(app);
        await CallAsync(client, "animation.preview", Pose());
        var shown = await CallAsync(client, "vrm.preview_expressions", Weights(("happy", 0.25), ("blink", 3)));

        Assert.True(shown["preview"]!.GetValue<bool>());
        Assert.Equal("""{"name":"happy","isBinary":false,"overrideMouth":"none","overrideBlink":"blend","overrideLookAt":"none","input":0.25,"effective":0.25}""", Of(shown, "happy"));
        Assert.Equal("""{"name":"blink","isBinary":false,"overrideMouth":"none","overrideBlink":"none","overrideLookAt":"none","input":1,"effective":0.75}""", Of(shown, "blink"));
        Assert.Equal([0.25f, 0.75f], Morphs(app, hero));
        var state = await CallAsync(client, "vrm.expression_state", new() { ["entity"] = "hero" });
        Assert.True(JsonNode.DeepEquals(shown, state["updates"]![0]), state.ToJsonString());
        Assert.Empty((await CallAsync(client, "vrm.expression_state", new() { ["entity"] = "hero", ["since"] = state["cursor"]!.DeepClone() }))["updates"]!.AsArray());

        // A misspelt name changes nothing.
        await RefusedAsync(client, "vrm.preview_expressions", Weights(("happy", 1), ("hapy", 1)), IcicleErrorCodes.InvalidParams, "weights.hapy");
        Assert.Equal([0.25f, 0.75f], Morphs(app, hero));

        // No weights end the Expressions and leave the pose.
        var ended = await CallAsync(client, "vrm.preview_expressions", Weights());
        Assert.False(ended["preview"]!.GetValue<bool>());
        Assert.Equal([0f, 0f], Morphs(app, hero));
        Assert.Equal([5f, 10f, 15f], Translation(app, hero));
        Assert.Null(app.World.Get(hero, VrmComponents.ExpressionPreview));
    }

    [Fact]
    public async Task InPlayModeTheExpressionStateIsWhatTheGameSet()
    {
        var (app, client, hero, _) = await StartAsync(AppMode.Play);
        await using var __ = app;
        await SettleAsync(app);
        VrmPlugin.SetExpression(app.World, hero, "happy", 0.5f);

        var state = (await CallAsync(client, "vrm.expression_state", new() { ["entity"] = "hero" }))["updates"]![0]!;

        Assert.False(state["preview"]!.GetValue<bool>());
        Assert.Equal(0.5, state["expressions"]!.AsArray().Single(static e => e!["name"]!.GetValue<string>() == "happy")!["input"]!.GetValue<double>());
        Assert.Equal("[null]", (await CallAsync(client, "vrm.expression_state", new() { ["entity"] = "nobody" }))["updates"]!.ToJsonString());
    }
}
