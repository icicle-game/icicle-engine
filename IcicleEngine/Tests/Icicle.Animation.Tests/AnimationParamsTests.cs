using System.Text.Json.Nodes;
using Icicle.Animation;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Vrm;

namespace Icicle.Animation.Tests;

/// <summary>What the animation and VRM Inspection Methods make of their params.</summary>
public sealed class AnimationParamsTests
{
    private const string Clip = "icicle.animationClip:wave.anim";
    private const string Rig = "icicle.scene:rig.scene";
    private const int Hero = 0, Actor = 1;
    private static readonly uint Face = AnimationCodec.TargetId("Rig/Face");

    /// <summary>An App with what every method needs: a VRM Scene Instance and an Entity with an Animation Controller.</summary>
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
            TransformPlugin.Instance, AnimationPlugin.Instance,
            VrmPlugin.Instance, InspectionPlugin.Instance, new PluginDefinition("test.assets", register: [files]),
        ]));
        await app.StartAsync();
        Entity[] spawned =
        [
            app.World.Spawn(
                CoreComponents.SceneId.Init("hero"), CoreComponents.Transform.Init(),
                SceneComponents.SceneInstance.Init(("scene", app.Assets.Load(Rig))),
                VrmComponents.Model.Init(("vrm", app.Assets.Load("icicle.vrm:hero.vrm")))),
            app.World.Spawn(
                CoreComponents.SceneId.Init("actor"), CoreComponents.Transform.Init(),
                AnimationComponents.AnimationPlayer.Init(),
                AnimationComponents.AnimationController.Init(("graph", app.Assets.Load($"{AnimationGraphCodec.KindId}:hero.animgraph")))),
        ];
        Assert.Equal([Hero, Actor], spawned.Select(static e => (int)e.Raw));
        app.Assets.Load(Clip);
        await app.Assets.SettledAsync();
        app.Step(0);
        app.Step(0);
        return app;
    }

    private static readonly Dictionary<string, JsonObject> Samples = new()
    {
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
    public Task EveryAnimationAndVrmMethodGivesOneAnswerForEveryFormOfANumber() =>
        ParamForms.AssertOneAnswerAsync(NewAppAsync, Samples, "animation", "vrm");
}
