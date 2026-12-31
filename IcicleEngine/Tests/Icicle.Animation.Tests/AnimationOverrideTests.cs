using System.Numerics;
using Icicle.Core;

namespace Icicle.Animation.Tests;

public sealed class AnimationOverrideTests
{
    [Fact]
    public async Task ItLiesOverThePlayerAndItsLayersOfThoseThatHaveIt()
    {
        var bone = AnimationCodec.TargetId("Rig/Bone");
        string Pose(float x, float y, float z) => AnimationCodec.ToToml(new AnimationClipData([new AnimationChannelData(bone, "translation", [0f], [x, y, z])], 1f));
        await using var app = App.Create(new AppOptions(
        [
            AnimationPlugin.Instance,
            new PluginDefinition("test.assets", register:
            [
                MemoryAssetSource.FromText("test.assets.source", new Dictionary<string, string> { ["Base.anim"] = Pose(1f, 0f, 0f), ["Layer.anim"] = Pose(0f, 4f, 0f), ["Over.anim"] = Pose(10f, 10f, 10f) }),
            ]),
        ]));
        await app.StartAsync();
        AssetHandle Clip(string name) => app.Assets.Load($"icicle.animationClip:{name}.anim");
        var player = new AnimationPlayer();
        (player.Clip[0], player.Weight[0]) = (Clip("Base"), 1f);
        var layers = new AnimationLayers();
        (layers.Clip[0], layers.Weight[0], layers.LayerWeight[0]) = (Clip("Layer"), 1f, 0.5f);
        var over = new AnimationOverride { Weight = 0.5f };
        (over.Clip[1], over.Share[1]) = (Clip("Over"), 1f);
        await app.Assets.SettledAsync();

        Entity Figure(params ComponentInit[] plays)
        {
            var root = app.World.Spawn([new Transform(), .. plays]);
            return app.World.Spawn(new Transform(new(7f, 7f, 7f)), new AnimationTarget { Id = bone }, new ChildOf(root));
        }
        // Their Bones are in one Chunk, so that what is kept from one to the next would show.
        var (both, plain, alone, layered, still) = (Figure(player, layers, over), Figure(player), Figure(player, over), Figure(player, layers), Figure(new AnimationPlayer(), over));
        Vector3 Of(Entity entity) => app.World.Get<Transform>(entity).Translation;
        app.Step(0.1);
        Assert.Equal((new Vector3(5.25f, 6f, 5f), new Vector3(1f, 0f, 0f), new Vector3(5.5f, 5f, 5f), new Vector3(0.5f, 2f, 0f), new Vector3(8.5f)),
            (Of(both), Of(plain), Of(alone), Of(layered), Of(still)));

        foreach (var entity in new[] { both, alone, still }) app.World.Remove<AnimationOverride>(app.World.Get<ChildOf>(entity).Parent);
        app.Step(0.1);
        Assert.Equal((new Vector3(0.5f, 2f, 0f), new Vector3(1f, 0f, 0f), new Vector3(7f)), (Of(both), Of(alone), Of(still)));
    }

    [Fact]
    public async Task AWorldThatWentBackHasWhatTheGameWroteUnderIt()
    {
        var bone = AnimationCodec.TargetId("Rig/Bone");
        AssetHandle clip = default, turn = default;
        Entity root = default, joint = default;
        var game = SystemDefinition.Define("test.game", on: CoreSchedules.Update, paramsMap: new() { ["world"] = SystemParam.World() }, run: ctx =>
        {
            var frame = ctx.World.GetResource(CoreResources.Time).Frame;
            var over = new AnimationOverride { Weight = 0.5f };
            (over.Clip[0], over.Share[0]) = (clip, 0.5f);
            if (frame % 20 == 10) ctx.World.Set(root, over);
            (over.Clip[1], over.Share[1]) = (turn, 0.5f);
            if (frame % 20 == 6) ctx.World.Set(root, over);
            if (frame % 20 == 12) ctx.World.Remove<AnimationOverride>(root);
            if (frame % 20 is 3 or 16) ctx.World.Set(joint, new Transform(new Vector3(frame, 0f, 0f)));
        });
        await using var app = App.Create(new AppOptions(
        [
            AnimationPlugin.Instance,
            new PluginDefinition("test.assets", register:
            [
                MemoryAssetSource.FromText("test.assets.source", new Dictionary<string, string>
                {
                    ["Over.anim"] = AnimationCodec.ToToml(new AnimationClipData([new AnimationChannelData(bone, "translation", [0f], [10f, 10f, 10f])], 1f)),
                    ["Turn.anim"] = AnimationCodec.ToToml(new AnimationClipData([new AnimationChannelData(bone, "rotation", [0f], [0f, 1f, 0f, 0f])], 1f)),
                }),
                game,
            ]),
        ]));
        await app.StartAsync();
        (clip, turn) = (app.Assets.Load("icicle.animationClip:Over.anim"), app.Assets.Load("icicle.animationClip:Turn.anim"));
        await app.Assets.SettledAsync();
        root = app.World.Spawn(new Transform(), new AnimationPlayer());
        joint = app.World.Spawn(new Transform(), new AnimationTarget { Id = bone }, new ChildOf(root));
        app.Step(0.0);

        var test = new SyncTest(app, 5);
        StepImage? middle = null;
        List<Transform> shown = [];
        for (var step = 0; step < 60; step++)
        {
            if (step == 28) middle = app.Capture();
            test.BeforeStep();
            app.Step(1.0 / 60);
            var different = test.AfterStep();
            Assert.True(different is null, $"Step {step}: {string.Join('\n', (different ?? []).Take(4))}");
            shown.Add(app.World.Get<Transform>(joint));
        }
        Assert.Equal((60, 0), (test.Compared, test.Restarts));

        for (var again = 0; again < 2; again++)
        {
            app.GoBack(middle!);
            for (var step = 28; step < 60; step++)
            {
                app.Step(1.0 / 60);
                Assert.Equal(shown[step], app.World.Get<Transform>(joint));
            }
        }
    }

    [Fact]
    public async Task AWorldThatWentBackToBeforeTheFirstOneKeepsWhatIsWrittenNow()
    {
        var bone = AnimationCodec.TargetId("Rig/Bone");
        await using var app = App.Create(new AppOptions(
        [
            AnimationPlugin.Instance,
            new PluginDefinition("test.assets", register:
            [
                MemoryAssetSource.FromText("test.assets.source", new Dictionary<string, string>
                {
                    ["Over.anim"] = AnimationCodec.ToToml(new AnimationClipData([new AnimationChannelData(bone, "translation", [0f], [10f, 10f, 10f])], 1f)),
                }),
            ]),
        ]));
        await app.StartAsync();
        var over = new AnimationOverride { Weight = 1f };
        (over.Clip[0], over.Share[0]) = (app.Assets.Load("icicle.animationClip:Over.anim"), 1f);
        await app.Assets.SettledAsync();
        var root = app.World.Spawn(new Transform(), new AnimationPlayer());
        var joint = app.World.Spawn(new Transform(new(7f, 7f, 7f)), new AnimationTarget { Id = bone }, new ChildOf(root));
        var before = app.Capture();
        app.World.Set(root, over);
        app.Step(0.1);
        Assert.Equal(new Vector3(10f), app.World.Get<Transform>(joint).Translation);

        // This time the game does something else.
        app.GoBack(before);
        app.World.Set(joint, new Transform(new(3f, 3f, 3f)));
        app.Step(0.1);
        Assert.Equal(new Vector3(3f), app.World.Get<Transform>(joint).Translation);
        app.World.Set(root, over);
        app.Step(0.1);
        app.World.Remove<AnimationOverride>(root);
        app.Step(0.1);
        Assert.Equal(new Vector3(3f), app.World.Get<Transform>(joint).Translation);
    }
}
