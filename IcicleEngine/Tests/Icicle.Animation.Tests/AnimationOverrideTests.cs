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
}
