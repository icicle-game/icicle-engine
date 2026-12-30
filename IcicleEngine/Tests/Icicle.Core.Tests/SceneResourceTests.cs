using System.Text.Json.Nodes;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

[IcicleResource("weather.Round")]
public partial struct SceneRound
{
    public uint Best;
}

[IcicleResource("weather.Now")]
public partial struct SceneWeather
{
    public float Rain;
}

/// <summary>Which Resources a Scene saved in the Editor holds.</summary>
public sealed class SceneResourceTests
{
    private static async Task<App> StartAsync(AppMode mode, uint best, uint seed, double fixedStep)
    {
        var app = App.Create(new AppOptions(
            [InspectionPlugin.Instance, new PluginDefinition("weather", register: [SceneRound.Definition, SceneWeather.Definition],
                startSync: (ctx, _) => ctx.World.SetResource(new SceneRound { Best = best }))],
            Configure: new Dictionary<string, JsonObject> { ["icicle.app"] = new() { ["seed"] = seed, ["fixedStep"] = fixedStep } },
            ExecutorMode: ExecutorMode.Single, Mode: mode));
        await app.StartAsync();
        return app;
    }

    [Fact]
    public async Task ASceneOfTheEditorLeavesTheGameWhatItStartsWith()
    {
        await using var editor = await StartAsync(AppMode.Edit, best: 3, seed: 1, fixedStep: 0.02);
        editor.World.SetResource(new SceneWeather { Rain = 0.5f });
        var saved = (JsonObject)(await new ProtocolClient(editor.Inspection.CreateHandler()).CallAsync("scene.save"))!["scene"]!;
        Assert.Equal("""{"weather.Now":{"rain":0.5}}""", JsonUtil.ToCompactJson(saved["resources"]));

        await using var game = await StartAsync(AppMode.Play, best: 5, seed: 2, fixedStep: 0.01);
        var random = game.World.GetResourceWords(CoreResources.Rng).ToArray();
        SceneCodec.LoadScene(game.World, saved, SceneLoadMode.Replace);
        Assert.Equal(5u, game.World.Resource<SceneRound>().Best);
        Assert.Equal(0.5f, game.World.Resource<SceneWeather>().Rain);
        Assert.Equal(0.01f, game.World.Resource<FixedTimeData>().Step);
        Assert.Equal(random, game.World.GetResourceWords(CoreResources.Rng).ToArray());
    }

    [Fact]
    public async Task AnotherSceneInTheEditorDoesNotKeepTheResourcesOfTheOneBefore()
    {
        await using var editor = await StartAsync(AppMode.Edit, best: 3, seed: 1, fixedStep: 0.02);
        var client = new ProtocolClient(editor.Inspection.CreateHandler());
        editor.World.SetResource(new SceneWeather { Rain = 0.5f });
        JsonObject Scene(string id) => new() { ["scene"] = new JsonObject { ["format"] = SceneDocument.CurrentFormat, ["components"] = new JsonObject { [id] = 1 }, ["entities"] = new JsonArray() }, ["mode"] = "replace" };

        await Assert.ThrowsAnyAsync<Exception>(() => client.CallAsync("scene.load", Scene("weather.Unknown")));
        Assert.Equal(0.5f, editor.World.Resource<SceneWeather>().Rain);
        await client.CallAsync("scene.load", Scene("icicle.ChildOf"));
        Assert.Equal(0f, editor.World.Resource<SceneWeather>().Rain);
        Assert.Equal(3u, editor.World.Resource<SceneRound>().Best);
    }
}
