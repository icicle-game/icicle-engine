using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;

namespace Icicle.Core.Tests;

/// <summary>Plays one of the tunes that are registered.</summary>
[IcicleComponent("game.Radio")]
public partial struct Radio
{
    [IcicleField(RegistryKind = "game.tune")] public FixedString64 Playing = "game.waltz";
}

internal sealed class Tune(RegistryKind<Tune> kind, string id) : IDefinedEntry
{
    public string Id => id;
    public IRegistryKind Kind => kind;
    public void Apply(IAppBuilder app) => app.Add(kind, this);
}

/// <summary>What Core's Inspection Methods answer and what they refuse.</summary>
public sealed class InspectionResultsTests
{
    private static async Task<(App App, ProtocolClient Client, List<JsonObject> Pushed)> StartAsync(params IRegistrable[] more)
    {
        // Step Profiles take a Host with a clock.
        var app = App.Create(new AppOptions(Mode: AppMode.Play, Host: new MultithreadedHost(), Plugins:
        [
            TransformPlugin.Instance, InputPlugin.Instance, StoragePlugin.Instance, InspectionPlugin.Instance,
            new PluginDefinition("game.test", register: more),
        ]));
        await app.StartAsync();
        var (client, pushed) = Connect(app);
        return (app, client, pushed);
    }

    private static (ProtocolClient Client, List<JsonObject> Pushed) Connect(App app)
    {
        var pushed = new List<JsonObject>();
        return (new ProtocolClient(app.Inspection.CreateHandler(new InspectionServeOptions(Notify: m => pushed.Add(JsonNode.Parse(m)!.AsObject())))), pushed);
    }

    private static async Task<JsonObject> CallAsync(ProtocolClient client, string method, string parameters = "{}") =>
        (await client.CallAsync(method, JsonNode.Parse(parameters)!.AsObject()))!.AsObject();

    private static async Task RefusedAsync(ProtocolClient client, string method, string parameters, string path, string code = IcicleErrorCodes.InvalidParams)
    {
        var error = await Assert.ThrowsAsync<IcicleError>(() => CallAsync(client, method, parameters));
        Assert.Equal((code, path), (error.Code, error.Path));
    }

    private static void AssertJson(string expected, JsonNode? actual) =>
        Assert.True(JsonNode.DeepEquals(JsonNode.Parse(expected), JsonNode.Parse(actual?.ToJsonString() ?? "null")), $"Expected {expected}\nbut was {actual?.ToJsonString()}");

    [Fact]
    public async Task InputStateTellsTheActionsAxesGamepadsAndTouchesOfTheLastStep()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        await CallAsync(client, "input.bind", """{"action":"right","bindings":[{"kind":"key","code":"KeyD"}]}""");
        await CallAsync(client, "input.bind", """{"action":"up","bindings":[{"kind":"key","code":"KeyW"}]}""");
        await CallAsync(client, "input.bind", """{"action":"move","axis2d":{"x":"right","y":"up"}}""");
        await CallAsync(client, "input.send", """
            {"events":[{"kind":"key","code":"KeyD"},{"kind":"gamepad","gamepadId":1,"buttons":1,"axes":[0.5]},{"kind":"touch","phase":"start","touchId":7,"x":3,"y":4}]}
            """);
        await CallAsync(client, "app.step");

        AssertJson("""
            {
              "keys":["KeyD"],"mouseButtons":[],"mousePosition":[0,0],"mouseDelta":[0,0],"wheelDelta":[0,0],
              "actions":{"right":1,"up":0},"axes2d":{"move":[1,0]},
              "gamepads":[{"gamepadId":1,"buttons":1,"axes":[0.5,0,0,0,0,0]}],
              "touches":[{"touchId":7,"x":3,"y":4}]
            }
            """, await CallAsync(client, "input.state"));
    }

    [Fact]
    public async Task InputBindReplacesAndClearsWhatInputBindingsLists()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        AssertJson("""{"actions":{},"axes2d":{}}""", await CallAsync(client, "input.bindings"));
        AssertJson("""{"action":"fire","count":2}""", await CallAsync(client, "input.bind",
            """{"action":"fire","bindings":[{"kind":"key","code":"KeyF"},{"kind":"mouseButton","button":1}]}"""));
        AssertJson("""{"action":"fire","count":1}""", await CallAsync(client, "input.bind", """{"action":"fire","bindings":[{"kind":"key","code":"Space"}]}"""));
        AssertJson("""{"action":"aim","count":1}""", await CallAsync(client, "input.bind", """{"action":"aim","axis2d":{"x":"fire","y":"fire","normalize":false}}"""));
        AssertJson("""
            {"actions":{"fire":[{"kind":"key","code":"Space","scale":1}]},"axes2d":{"aim":{"x":"fire","y":"fire","normalize":false}}}
            """, await CallAsync(client, "input.bindings"));
        AssertJson("""{"action":"aim","count":0}""", await CallAsync(client, "input.bind", """{"action":"aim","clear":true}"""));
        AssertJson("""{"action":"fire","count":0}""", await CallAsync(client, "input.bind", """{"action":"fire","clear":true}"""));
        AssertJson("""{"actions":{},"axes2d":{}}""", await CallAsync(client, "input.bindings"));

        await RefusedAsync(client, "input.bind", """{"action":"fire"}""", "");
        await RefusedAsync(client, "input.bind", """{"action":"fire","bindings":[],"clear":true}""", "");
        await RefusedAsync(client, "input.bind", """{"action":"move","axis2d":{"x":"left","y":"up"}}""", "axis2d.x");
    }

    [Fact]
    public async Task PerfCountersAreReadByNameAndAnUnknownNameIsRefused()
    {
        var (app, client, _) = await StartAsync(new PerfCounter("game.seven", static _ => 7), new PerfCounter("game.eight", static _ => 8));
        await using var __ = app;
        await CallAsync(client, "app.step", """{"frames":3}""");
        var read = await CallAsync(client, "perf.read", """{"names":["game.seven"]}""");
        AssertJson("""{"game.seven":7}""", read["counters"]);
        AssertJson("3", read["frame"]);
        await RefusedAsync(client, "perf.read", """{"names":["game.seven","game.nine"]}""", "names[1]", IcicleErrorCodes.UnknownName);
    }

    [Fact]
    public async Task PerfProfilesGiveSpansOnlyWhenAskedFor()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        app.Step(1);
        Assert.False(Assert.Single((await CallAsync(client, "perf.profiles"))["profiles"]!.AsArray())!.AsObject().ContainsKey("spans"));
        Assert.NotEmpty(Assert.Single((await CallAsync(client, "perf.profiles", """{"spans":true}"""))["profiles"]!.AsArray())!["spans"]!.AsArray());
    }

    [Fact]
    public async Task RegistrySchemaNamesThePluginOfEachComponentAndResourceAndTheIconsThereAre()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        var schemas = await CallAsync(client, "registry.schema");
        string Plugin(string of, string id) => schemas[of]![id]!["x-icicle"]!["plugin"]!.GetValue<string>();
        Assert.Equal(TransformPlugin.Instance.Name, Plugin("components", "icicle.Transform"));
        Assert.Equal("icicle.app", Plugin("components", "icicle.SceneId"));
        JsonNode? Icon(string id) => schemas["components"]![id]!["x-icicle"]!["icon"];
        Assert.Equal("transform", Icon("icicle.Transform")!.GetValue<string>());
        Assert.Null(Icon("icicle.SceneId"));
        // By this the Editor keeps the App's own Resources out of the Inspector.
        Assert.Equal(["icicle.app", "icicle.app", "icicle.app"], new[] { "icicle.Time", "icicle.FixedTime", "icicle.Rng" }.Select(id => Plugin("resources", id)));
        Assert.Equal(StoragePlugin.Instance.Name, Plugin("resources", "icicle.Storage"));
    }

    [Fact]
    public async Task AFieldThatNamesAnEntryOfARegistryOffersTheOnesThereAre()
    {
        var tune = new RegistryKind<Tune>("game.tune", [Verb.Add, Verb.Disable]);
        await using var app = App.Create(new AppOptions(Plugins:
        [
            InspectionPlugin.Instance,
            new PluginDefinition("game", register:
            [
                Radio.Definition, new Tune(tune, "game.waltz"), new Tune(tune, "game.silence"), new Tune(tune, "game.polka"),
                RegistryOverrides.Disable(tune, "game.silence"),
            ]),
        ]));
        await app.StartAsync();
        var (client, _) = Connect(app);

        var playing = (await CallAsync(client, "registry.schema"))["components"]!["game.Radio"]!["properties"]!["playing"]!;
        Assert.Equal(["game.waltz", "game.polka"], playing["enum"]!.AsArray().Select(static name => name!.GetValue<string>()));
        Assert.Equal("game.waltz", playing["default"]!.GetValue<string>());
    }

    [Fact]
    public async Task OnlyTheClientThatSubscribedEndsASubscription()
    {
        var (app, client, pushed) = await StartAsync();
        await using var __ = app;
        var (other, _) = Connect(app);
        var id = (await CallAsync(client, "rpc.subscribe", """{"method":"log.read"}"""))["subscription"]!.GetValue<string>();
        await RefusedAsync(other, "rpc.unsubscribe", $$"""{"subscription":"{{id}}"}""", "subscription");
        await RefusedAsync(client, "rpc.unsubscribe", """{"subscription":"sub-99"}""", "subscription");

        app.Log.Write(LogLevel.Info, "test", "heard");
        app.Step(1);
        Assert.Single(pushed);
        await CallAsync(client, "rpc.unsubscribe", $$"""{"subscription":"{{id}}"}""");
        app.Log.Write(LogLevel.Info, "test", "not heard");
        app.Step(1);
        Assert.Single(pushed);
        await RefusedAsync(client, "rpc.unsubscribe", $$"""{"subscription":"{{id}}"}""", "subscription");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PauseAndResumeShowInAppInfoWithADriverOrWithout(bool driven)
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        app.Step(1);
        var frames = new Queue<Action<double>>();
        if (driven) AppDriver.Start(app, frames.Enqueue);
        AssertJson(driven ? "false" : "null", (await CallAsync(client, "app.info"))["paused"]);
        AssertJson("""{"frame":1}""", await CallAsync(client, "app.pause"));
        AssertJson("true", (await CallAsync(client, "app.info"))["paused"]);
        await CallAsync(client, "app.step");
        AssertJson("""{"frame":2}""", await CallAsync(client, "app.resume"));
        AssertJson("false", (await CallAsync(client, "app.info"))["paused"]);
    }

    [Fact]
    public async Task StorageReadsNameTheBackendAndTheKey()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        await CallAsync(client, "storage.set", """{"key":"slot/1","value":"saved"}""");
        AssertJson("""{"backend":"memory","keys":["slot/1"]}""", await CallAsync(client, "storage.list"));
        AssertJson("""{"key":"slot/1","value":"saved"}""", await CallAsync(client, "storage.get", """{"key":"slot/1"}"""));
        AssertJson("""{"key":"slot/2","value":null}""", await CallAsync(client, "storage.get", """{"key":"slot/2"}"""));
    }

    [Fact]
    public async Task AScreenColorIsThreeNumbersFromZeroToOne()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        await CallAsync(client, "screen.print", """{"text":"edge","color":[0,0.5,1]}""");
        await RefusedAsync(client, "screen.print", """{"text":"bright","color":[0,0,1.5]}""", "color[2]");
        await RefusedAsync(client, "screen.print", """{"text":"dark","color":[-0.1,0,0]}""", "color[0]");
        AssertJson("[0,0.5,1]", Assert.Single((await CallAsync(client, "screen.read"))["messages"]!.AsArray())!["color"]);
    }

    [Fact]
    public async Task WorldHashTellsTheFrameItIsOf()
    {
        var (app, client, _) = await StartAsync();
        await using var __ = app;
        app.Step(1);
        app.Step(1);
        var read = await CallAsync(client, "world.hash");
        AssertJson("2", read["frame"]);
        Assert.Equal(WorldHasher.Compute(app.World).Hash, read["hash"]!.GetValue<string>());
    }

    [Fact]
    public async Task AssetChangesTellTheGenerationTheErrorAndTheReferenceAFirstAssetIdGives()
    {
        var files = MemoryAssetSource.FromText("game.mem", new Dictionary<string, string> { ["red.mat"] = "color = \"red\"\n", ["bad.mat"] = "color = \"none\"\n" });
        var (app, client, _) = await StartAsync(files, AssetWriteTests.Material);
        await using var __ = app;
        async Task<JsonArray> ChangesAsync(long since)
        {
            await app.Assets.SettledAsync();
            app.Step(0);
            return (await CallAsync(client, "asset.changes", $$"""{"since":{{since}}}"""))["changes"]!.AsArray();
        }

        var red = app.Assets.Load("game.material:red.mat");
        await ChangesAsync(0);
        app.Assets.Reload("game.material:red.mat");
        await ChangesAsync(0);
        var bad = app.Assets.Load("game.material:bad.mat");
        var changes = await ChangesAsync(0);
        AssertJson($$"""{"handle":{{red}},"ref":"game.material:red.mat","generation":1,"event":"loaded"}""", changes[0]);
        AssertJson($$"""{"handle":{{red}},"ref":"game.material:red.mat","generation":2,"event":"reloaded"}""", changes[1]);
        AssertJson($$"""{"handle":{{bad}},"ref":"game.material:bad.mat","generation":1,"event":"failed","error":"needs a color"}""", changes[2]);

        var id = (await CallAsync(client, "asset.assign_ids", """{"paths":["red.mat"]}"""))["assigned"]![0]!["id"]!.GetValue<string>();
        var renamed = (await ChangesAsync(3)).First(static c => c!["event"]!.GetValue<string>() == "renamed")!;
        AssertJson($$"""{"handle":{{red}},"ref":"game.material:{{id}}","generation":2,"event":"renamed","previousRef":"game.material:red.mat"}""", renamed);
    }

    [Theory]
    [InlineData("asset.load", """{"ref":"red"}""", "ref")]
    [InlineData("asset.load", """{"ref":"game.material:../red.mat"}""", "ref")]
    [InlineData("asset.reload", """{"ref":"game.material:/red.mat"}""", "ref")]
    [InlineData("asset.reload", """{"ref":"game.material:#made"}""", "ref")]
    [InlineData("asset.info", """{"ref":"red"}""", "ref")]
    [InlineData("asset.release", """{"ref":"red"}""", "ref")]
    [InlineData("asset.referrers", """{"ref":"game.material:a\\b"}""", "ref")]
    [InlineData("asset.preview", """{"ref":"red","json":{}}""", "ref")]
    [InlineData("asset.resolve", """{"ref":"../red.mat"}""", "ref")]
    [InlineData("asset.extract", """{"ref":"red","path":"new.mat"}""", "ref")]
    [InlineData("asset.read", """{"path":"../red.mat"}""", "path")]
    [InlineData("asset.file", """{"path":"../red.mat"}""", "path")]
    [InlineData("asset.write", """{"path":"../red.mat","text":""}""", "path")]
    [InlineData("asset.write", """{"path":"red.mat#name","text":""}""", "path")]
    [InlineData("asset.write", """{"path":".git/red.mat","text":"","create":true}""", "path")]
    [InlineData("asset.write", """{"path":"red.png","base64":"not base64"}""", "base64")]
    [InlineData("asset.configure", """{"path":"../red.mat","patch":{}}""", "path")]
    [InlineData("asset.copy", """{"from":"../red.mat","to":"new.mat"}""", "from")]
    [InlineData("asset.copy", """{"from":"red.mat","to":"/new.mat"}""", "to")]
    [InlineData("asset.copy", """{"from":"red.mat","to":"node_modules/new.mat"}""", "to")]
    [InlineData("asset.move", """{"from":"red.mat","to":"../new.mat"}""", "to")]
    [InlineData("asset.delete", """{"path":"../red.mat"}""", "path")]
    [InlineData("asset.assign_ids", """{"paths":["red.mat","../red.mat"]}""", "paths[1]")]
    public async Task AnAssetMethodRefusesAReferencePathOrTextThatIsNoneByItsKey(string method, string parameters, string path)
    {
        var (app, client, _) = await StartAsync(MemoryAssetSource.FromText("game.mem", new Dictionary<string, string> { ["red.mat"] = "color = \"red\"\n" }), AssetWriteTests.Material);
        await using var __ = app;
        await RefusedAsync(client, method, parameters, path);
    }

    [Theory]
    [InlineData("asset.load", """{"ref":"game.mateiral:red.mat"}""", "ref")]
    [InlineData("asset.copy", """{"from":"rde.mat","to":"new.mat"}""", "from")]
    public async Task AnAssetMethodRefusesANameThatIsUnknown(string method, string parameters, string path)
    {
        var (app, client, _) = await StartAsync(MemoryAssetSource.FromText("game.mem", new Dictionary<string, string> { ["red.mat"] = "color = \"red\"\n" }), AssetWriteTests.Material);
        await using var __ = app;
        await RefusedAsync(client, method, parameters, path, IcicleErrorCodes.UnknownName);
    }
}
