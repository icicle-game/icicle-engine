using Icicle.Core;

namespace Icicle.Core.Tests;

public sealed class SceneTransitionTests
{
    [Fact]
    public async Task LevelRootsKeepAuthoredHierarchyAndDoNotClaimSessionIds()
    {
        const string scene = "icicle.scene:level.scene";
        var source = MemoryAssetSource.FromText("game.files", new Dictionary<string, string>
        {
            ["level.scene"] = """
                format = "icicle.scene@1"
                [components]
                "icicle.ChildOf" = 1
                [[entities]]
                id = "player"
                [[entities]]
                id = "hat"
                [entities.components."icicle.ChildOf"]
                parent = "player"
                """,
        });
        await using var app = App.Create(new AppOptions([new PluginDefinition("game.test", register: [source])]));
        await app.StartAsync();
        var session = app.World.Spawn(CoreComponents.SceneId.Init("player"));
        using var levels = new SceneTransition(app.World);
        foreach (var accepted in new[] { true, false, true })
        {
            var old = levels.Entities.ToArray();
            levels.Request(scene);
            await app.Assets.SettledAsync();
            app.Step(0);
            levels.Update(_ => accepted);
            Assert.Equal(accepted ? SceneTransitionState.Active : SceneTransitionState.Failed, levels.State);
            Assert.Equal(2, levels.Entities.Count);
            Assert.Null(app.World.Get(levels.Entities[0], CoreComponents.ChildOf));
            Assert.Equal(levels.Entities[0], app.World.Get(levels.Entities[1], CoreComponents.ChildOf)!["parent"]);
            Assert.Equal(session, app.World.FindBySceneId("player"));
            Assert.All(old, entity => Assert.Equal(!accepted, app.World.Alive(entity)));
            Assert.Equal(3, app.World.AliveEntityCount);
        }
        levels.Dispose();
        Assert.Equal(1, app.World.AliveEntityCount);
    }

    [Fact]
    public async Task BrokenDependencyKeepsOldLevelAndCanRetryWithoutAnExtraStep()
    {
        const string player = "id = \"p123456789\"\nformat = \"icicle.scene@1\"\n[[entities]]\nid = \"player\"\n";
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["old.scene"] = player,
            ["next.scene"] = """
                id = "n123456789"
                format = "icicle.scene@1"
                [components]
                "icicle.SceneInstance" = 1
                [[entities]]
                id = "gate"
                [entities.components."icicle.SceneInstance"]
                scene = "icicle.scene:missing.scene"
                """,
        });
        await using var app = App.Create(new AppOptions([new PluginDefinition("game.test", register: [source])]));
        await app.StartAsync();
        using var levels = new SceneTransition(app.World);
        async Task Load(string reference)
        {
            levels.Request(reference);
            for (int i = 0; i < 5 && levels.State == SceneTransitionState.Loading; i++)
            {
                await app.Assets.SettledAsync();
                app.Step(.01);
                levels.Update();
            }
        }

        await Load("icicle.scene:old.scene");
        var first = Assert.Single(levels.Entities);
        await Load("icicle.scene:next.scene");
        Assert.Equal(SceneTransitionState.Failed, levels.State);
        Assert.True(app.World.Alive(first));
        Assert.Equal(first, Assert.Single(levels.Entities));
        await source.WriteAsync("missing.scene", System.Text.Encoding.UTF8.GetBytes(player.Replace("p123456789", "q123456789")));
        await Load("icicle.scene:next.scene");
        Assert.True(levels.State == SceneTransitionState.Active, levels.Error);
        Assert.False(app.World.Alive(first));
        Assert.True(app.World.Alive(Assert.Single(levels.Entities)));
    }


    [Fact]
    public async Task AFailedOrCanceledSwitchKeepsTheOldLevelAndRetiresOnlyItsOwnEntities()
    {
        const string a = "icicle.scene:assets/a.scene";
        const string b = "icicle.scene:assets/b.scene";
        const string bad = "icicle.scene:assets/bad.scene";
        var source = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string>
        {
            ["assets/a.scene"] = "id = \"a123456789\"\nformat = \"icicle.scene@1\"\n[[entities]]\nid = \"player\"\n",
            ["assets/b.scene"] = "id = \"b123456789\"\nformat = \"icicle.scene@1\"\n[[entities]]\nid = \"player\"\n",
            ["assets/bad.scene"] = "id = \"c123456789\"\nformat = \"icicle.scene@1\"\n[[entities]]\nid = \"player\"\n[[entities]]\nid = \"player\"\n",
        });
        await using var app = App.Create(new AppOptions([new PluginDefinition("game.test", register: [source])]));
        await app.StartAsync();
        var camera = app.World.Spawn();
        using var levels = new SceneTransition(app.World);
        async Task Settle()
        {
            await app.Assets.SettledAsync();
            app.Step(0);
            levels.Update();
        }
        levels.Request(a);
        await Settle();
        Assert.Equal(SceneTransitionState.Active, levels.State);
        var player = Assert.Single(levels.Entities);
        levels.Request(b);
        levels.Cancel();
        await Settle();
        Assert.True(app.World.Alive(player));
        levels.Request(bad);
        await Settle();
        Assert.Equal(SceneTransitionState.Failed, levels.State);
        Assert.NotNull(levels.Error);
        Assert.True(app.World.Alive(player));
        levels.Request(b);
        await app.Assets.SettledAsync();
        app.Step(0);
        Entity rejected = default;
        levels.Update(candidate =>
        {
            rejected = Assert.Single(candidate);
            Assert.True(app.World.Alive(player));
            return false;
        });
        Assert.Equal(SceneTransitionState.Failed, levels.State);
        Assert.False(app.World.Alive(rejected));
        Assert.Equal(player, Assert.Single(levels.Entities));
        Assert.True(app.World.Alive(player));
        levels.Request(bad);
        for (var i = 0; i < 20; i++)
        {
            levels.Request(i % 2 == 0 ? b : a);
            await Settle();
            Assert.Equal(SceneTransitionState.Active, levels.State);
            Assert.False(app.World.Alive(player));
            player = Assert.Single(levels.Entities);
            Assert.True(app.World.Alive(player));
            Assert.True(app.World.Alive(camera));
        }
        levels.Dispose();
        app.Step(0);
        Assert.False(app.World.Alive(player));
        Assert.True(app.World.Alive(camera));
        Assert.DoesNotContain(app.Assets.GetEntries("icicle.scene"), info => info.State == AssetState.Ready);
    }
}
