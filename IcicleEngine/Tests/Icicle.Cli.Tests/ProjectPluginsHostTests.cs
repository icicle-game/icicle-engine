using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Host.Native;
using Icicle.Tests;

namespace Icicle.Cli.Tests;

/// <summary>Reading and changing the Optional Plugins of an open Project through its App Host.</summary>
public sealed class ProjectPluginsHostTests : IAsyncLifetime
{
    private const string Head = "# Mine.\n";
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"icicle-plugins-{Guid.NewGuid():N}");
    private NativeAppHost _host = null!;

    private string ManifestFile => Path.Combine(_root, "project.icicle");
    private string Manifest => File.ReadAllText(ManifestFile);

    private static string Tables(params string[] ids) => string.Concat(ids.Select(static id => $"\n[plugins.\"{id}\"]\n"));

    private void Write(string file, string text)
    {
        var path = Path.Combine(_root, file);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, text);
    }

    private void List(params string[] ids) => File.WriteAllText(ManifestFile, Head + TestProject.Manifest("gm00000001", "sc00000001").TrimEnd('\n') + "\n" + Tables(ids));

    private void Scene(params string[] components) => Write("Assets/main.scene", $"""
        id = "sc00000001"
        format = "icicle.scene@1"

        [components]
        {string.Join('\n', components.Select(static id => $"\"{id}\" = 1"))}

        """);

    public async Task InitializeAsync()
    {
        TestProject.Write(_root, """
            using Icicle.Core;
            public static class Game
            {
                static readonly PluginDefinition Weather = new("acme.weather", summary: "Rain and wind.", icon: "vfx",
                    config: new() { ["type"] = "object", ["properties"] = new System.Text.Json.Nodes.JsonObject { ["rain"] = new System.Text.Json.Nodes.JsonObject { ["type"] = "integer", ["default"] = 1 } } });
                public static IPlugin CreatePlugin() => new PluginDefinition("game", requires: [Icicle.Physics.Nav.NavPlugin.Instance], optional: [Weather]);
            }
            """, "sc00000001");
        List("icicle.nav");
        Scene();
        _host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { Engine = CliEnginePlugins.Default, Mode = AppMode.Edit },
            RequestFrame = static _ => { },
        });
    }

    public async Task DisposeAsync()
    {
        await _host.DisposeAsync();
        Directory.Delete(_root, recursive: true);
    }

    private ProtocolClient Client() => new(_host.Connect("main"));

    private async Task<JsonObject> PluginAsync(string id) =>
        ((JsonObject)(await Client().CallAsync("host.plugins"))!)["plugins"]!.AsArray().Single(p => (string)p!["id"]! == id)!.AsObject();

    private Task<JsonNode?> SetAsync(string plugins) => Client().CallAsync("host.set_plugins", new JsonObject { ["plugins"] = JsonNode.Parse(plugins) });

    private bool Registers(string component) => _host.TryGetApp("main")!.Registry.GetEntry(ComponentDefinition.Kind, component) is not null;

    [Fact]
    public async Task EachPluginTellsWhatItNeedsWhatNeedsItAndWhichFilesUseIt()
    {
        List("icicle.nav", "icicle.animation", "icicle.footIk", "icicle.physics.jolt", "icicle.stateTree");
        Scene("icicle.RigidBody");
        Write("Assets/Guard.statetree", """
            id = "gd00000001"
            format = "icicle.stateTree@1"
            [[states]]
            name = "walk"
            [states.components."icicle.NavAgent"]
            """);
        await _host.OpenProjectAsync(_root);

        static string Json(JsonNode? node) => JsonUtil.ToCompactJson(node);
        var footIk = await PluginAsync("icicle.footIk");
        Assert.Equal("engine", (string)footIk["group"]!);
        Assert.True((bool)footIk["on"]!);
        Assert.Equal("""["icicle.animation","icicle.physics.jolt"]""", Json(footIk["needs"]));
        Assert.Contains("icicle.FootIk", Json(footIk["registers"]));
        Assert.Equal("""["icicle.footIk"]""", Json((await PluginAsync("icicle.animation"))["neededBy"]));
        Assert.Equal("""["game"]""", Json((await PluginAsync("icicle.nav"))["neededBy"]));

        Assert.Equal("""["Assets/main.scene"]""", Json((await PluginAsync("icicle.physics.jolt"))["usedBy"]));
        Assert.Equal("""["Assets/Guard.statetree"]""", Json((await PluginAsync("icicle.nav"))["usedBy"]));
        // Nothing uses the tree.
        Assert.Equal("[]", Json((await PluginAsync("icicle.stateTree"))["usedBy"]));

        var weather = await PluginAsync("acme.weather");
        Assert.Equal("""{"id":"acme.weather","group":"game","on":false,"options":{},"schema":{"type":"object","properties":{"rain":{"type":"integer","default":1}}},"summary":"Rain and wind.","icon":"vfx","needs":[],"neededBy":[],"registers":[],"usedBy":[]}""", Json(weather));
    }

    [Fact]
    public async Task APluginThatIsAlwaysOnIsListedWhenItHasOptionsAndTakesThemFromTheFile()
    {
        await _host.OpenProjectAsync(_root);
        var before = Manifest;
        var always = ((JsonObject)(await Client().CallAsync("host.plugins"))!)["plugins"]!.AsArray().Where(static p => (string)p!["group"]! == "always").ToArray();
        Assert.Equal(["icicle.app", "icicle.render", "icicle.assetResidency"], always.Select(static p => (string)p!["id"]!));
        Assert.All(always, static p => Assert.True((bool)p!["on"]!));
        Assert.Equal("The same seed gives the same random numbers in every run.", (string)always[0]!["schema"]!["properties"]!["seed"]!["description"]!);

        await SetAsync("""{ "icicle.nav": {}, "icicle.app": { "seed": 7 } }""");
        Assert.Equal(7u, _host.TryGetApp("main")!.Seed);
        Assert.Equal("""{"seed":7}""", JsonUtil.ToCompactJson((await PluginAsync("icicle.app"))["options"]));
        Assert.Equal(before + Tables("icicle.app") + "seed = 7\n", Manifest);
    }

    [Fact]
    public async Task APluginWhoseOptionsAreSetInCodeSaysByWhom()
    {
        Write("Src/Game.cs", """
            using Icicle.Core;
            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game", requires: [PluginRef.From(Icicle.Physics.Jolt.JoltPhysicsPlugin.Instance, new() { ["substeps"] = 2 }), Icicle.Physics.Nav.NavPlugin.Instance]);
            }
            """);
        List("icicle.nav", "icicle.physics.jolt");
        await _host.OpenProjectAsync(_root);
        Assert.Equal("game", (string?)(await PluginAsync("icicle.physics.jolt"))["configuredBy"]);
        Assert.False((await PluginAsync("icicle.nav")).ContainsKey("configuredBy"));

        var twice = await Assert.ThrowsAsync<IcicleError>(() => SetAsync("""{ "icicle.nav": {}, "icicle.physics.jolt": { "substeps": 3 } }"""));
        Assert.Equal("\"icicle.physics.jolt\" has options in project.icicle and in \"game\". Keep one.", twice.Message);
        Assert.Equal("""[{"code":"plugin/config-twice","entryId":"icicle.physics.jolt"}]""", JsonUtil.ToCompactJson(twice.Data!["issues"]));
    }

    [Fact]
    public void AGameThatCannotBeBuiltTellsACommandLineWhichProblemsItHas()
    {
        var (exitCode, json) = HeadlessRunner.FormatCliError(new AppBuildError([
            new BuildIssue("system/unregistered", "System \"game.hud\" uses \"game.Score\", which no Plugin registers.", "game", "game.hud"),
            new BuildIssue("plugin/not-turned-on", "\"game\" requires \"icicle.nav\".", "game", "icicle.nav", Hint: "Add its table.")]));
        Assert.Equal(3, exitCode);
        var error = Assert.Single(JsonNode.Parse(json)!["errors"]!.AsArray())!;
        Assert.Equal("System \"game.hud\" uses \"game.Score\", which no Plugin registers.\n\"game\" requires \"icicle.nav\". Add its table.", (string?)error["message"]);
        Assert.Equal("""[{"code":"system/unregistered","entryId":"game.hud"},{"code":"plugin/not-turned-on","entryId":"icicle.nav"}]""", JsonUtil.ToCompactJson(error["issues"]));
    }

    [Fact]
    public async Task ANewOptionReachesTheResourceItSets()
    {
        await _host.OpenProjectAsync(_root);
        await SetAsync("""{ "icicle.nav": {}, "icicle.app": { "fixedStep": 0.125 } }""");
        Assert.Equal(0.125f, _host.TryGetApp("main")!.World.Resource<FixedTimeData>().Step);
    }

    [Fact]
    public async Task ANewListIsWrittenOnceTheAppRunsWithItAndThePreviousOneBringsTheFileBack()
    {
        await _host.OpenProjectAsync(_root);
        var before = Manifest;
        Assert.False(Registers("icicle.AudioSource"));

        var answer = await SetAsync("""{ "icicle.nav": {}, "icicle.audio": {}, "acme.weather": { "rain": 3 } }""");
        Assert.Equal(before + Tables("icicle.audio") + Tables("acme.weather") + "rain = 3\n", Manifest);
        Assert.True(Registers("icicle.AudioSource"));
        Assert.Equal(2, _host.Apps().Single().Generation);
        Assert.Equal("""{"rain":3}""", JsonUtil.ToCompactJson((await PluginAsync("acme.weather"))["options"]));

        // What the Host wrote itself is not a change to rebuild for.
        _host.PollCodeChanges();
        _host.PollCodeChanges();
        Assert.Equal(0, _host.Apps().Single().CodeChanges);

        await SetAsync(answer!["previous"]!.ToJsonString());
        Assert.Equal(before, Manifest);
        Assert.False(Registers("icicle.AudioSource"));
    }

    [Theory]
    [InlineData("""{ "icicle.audio": {} }""", "\"game\" requires \"icicle.nav\", which project.icicle does not turn on.")]
    [InlineData("""{ "icicle.nav": {}, "icicle.audio": {}, "icicle.footIk": {}, "icicle.physics.jolt": {} }""", "\"icicle.footIk\" requires \"icicle.animation\", which project.icicle does not turn on.")]
    [InlineData("""{ "icicle.nav": {}, "icicle.audio": {}, "acme.weather": { "rain": "much" } }""", "rain")]
    [InlineData("""{ "icicle.nav": {}, "icicle.audio": {}, "icicle.phisics.jolt": {} }""", "Did you mean \"icicle.physics.jolt\"?")]
    [InlineData("""{ "icicle.nav": {} }""", "\"icicle.audio\" cannot be turned off: a file uses what it registers: Assets/music.scene.")]
    public async Task AListThatDoesNotWorkChangesNothing(string plugins, string why)
    {
        List("icicle.nav", "icicle.audio");
        Write("Assets/music.scene", """
            id = "mu00000001"
            format = "icicle.scene@1"
            [components]
            "icicle.AudioSource" = 1
            """);
        await _host.OpenProjectAsync(_root);
        var before = Manifest;
        var app = _host.TryGetApp("main");

        var error = await Assert.ThrowsAsync<IcicleError>(() => SetAsync(plugins));
        Assert.Contains(why, error.Message, StringComparison.Ordinal);
        Assert.Equal(before, Manifest);
        Assert.Same(app, _host.TryGetApp("main"));
        Assert.Null(_host.Apps().Single().LastError);
    }

    [Fact]
    public async Task AFailureAfterTheFileWasWrittenIsToldAlthoughAnotherProgramChangedTheFileToo()
    {
        const string Meanwhile = "icicle.tests.meanwhile";
        Write("Src/Game.cs", $$"""
            using Icicle.Core;
            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game", requires: [Icicle.Physics.Nav.NavPlugin.Instance], register:
                    [SystemDefinition.Define("game.step", on: CoreSchedules.PostUpdate, run: static (TimeData _) => (System.AppDomain.CurrentDomain.GetData("{{Meanwhile}}") as System.Action)?.Invoke())]);
            }
            """);
        await using var host = await NativeAppHost.CreateAsync(new NativeAppHostOptions
        {
            Launch = new AppLaunchInputs { Engine = CliEnginePlugins.Default, Mode = AppMode.Edit },
            RequestFrame = static _ => { },
            Paused = true,
        });
        await host.OpenProjectAsync(_root);
        Task? disposing = null;
        // The first Step of the new build: the file is written, and the build has not taken its place.
        AppDomain.CurrentDomain.SetData(Meanwhile, () =>
        {
            File.AppendAllText(ManifestFile, "# another program\n");
            disposing = Task.Run(() => host.DisposeAppAsync("main"));
            Assert.True(SpinWait.SpinUntil(() => host.TryGetApp("main") is null, TimeSpan.FromSeconds(10)));
        });
        try
        {
            var error = await Assert.ThrowsAsync<IcicleError>(() => host.SetPluginsAsync(JsonNode.Parse("""{ "icicle.nav": {}, "icicle.audio": {} }""")!.AsObject()));
            Assert.Contains("The App \"main\" changed meanwhile.", error.Message, StringComparison.Ordinal);
            Assert.Contains("another program changed project.icicle meanwhile", error.Message, StringComparison.Ordinal);
            Assert.Contains("# another program", Manifest, StringComparison.Ordinal);
        }
        finally
        {
            AppDomain.CurrentDomain.SetData(Meanwhile, null);
        }
        await disposing!;
    }

    [Fact]
    public async Task WhatIsOpenAndNotSavedHoldsAPluginToo()
    {
        List("icicle.nav", "icicle.audio");
        await _host.OpenProjectAsync(_root);
        await Client().CallAsync("scene.load", new JsonObject
        {
            ["scene"] = TomlParser.Parse("""
                format = "icicle.scene@1"
                [components]
                "icicle.AudioSource" = 1
                [[entities]]
                id = "bell"
                [entities.components."icicle.AudioSource"]
                """),
        });
        var error = await Assert.ThrowsAsync<IcicleError>(() => SetAsync("""{ "icicle.nav": {} }"""));
        Assert.Contains("The open Scene has \"icicle.AudioSource\" of the Plugin \"icicle.audio\", which is not on.", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnEditOfTheFileCountsAsAChangeOfTheCodeAndARebuildTakesItUp()
    {
        await _host.OpenProjectAsync(_root);
        List("icicle.nav", "icicle.audio");
        var early = await Assert.ThrowsAsync<IcicleError>(() => SetAsync("""{ "icicle.nav": {} }"""));
        Assert.Contains("project.icicle has other [plugins] than the running App was built with.", early.Message, StringComparison.Ordinal);

        _host.PollCodeChanges();
        _host.PollCodeChanges();
        Assert.Equal(1, _host.Apps().Single().CodeChanges);
        await Client().CallAsync("host.rebuild_app", new JsonObject { ["appId"] = "main" });
        Assert.True(Registers("icicle.AudioSource"));
        Assert.True((bool)(await PluginAsync("icicle.audio"))["on"]!);

        List();
        var broken = await Assert.ThrowsAsync<IcicleError>(() => Client().CallAsync("host.rebuild_app", new JsonObject { ["appId"] = "main" }));
        Assert.Contains("\"game\" requires \"icicle.nav\"", broken.Message, StringComparison.Ordinal);
        Assert.True(Registers("icicle.AudioSource"));
    }

    [Fact]
    public async Task AProjectThatMissesPluginsOpensWithThemTurnedOn()
    {
        List();
        Scene("icicle.AudioSource", "icicle.FootIk");
        var before = Manifest;

        var missing = EnginePlugins.ToTurnOn(await Assert.ThrowsAnyAsync<Exception>(() => _host.OpenProjectAsync(_root)));
        Assert.Equal(["icicle.nav"], missing);
        // Opening with these alone still fails, and leaves the file.
        var more = EnginePlugins.ToTurnOn(await Assert.ThrowsAnyAsync<Exception>(() => _host.OpenProjectAsync(_root, missing)));
        Assert.Equal(["icicle.audio", "icicle.footIk", "icicle.animation", "icicle.physics.jolt"], more);
        Assert.Equal(before, Manifest);

        await _host.OpenProjectAsync(_root, [.. missing, .. more]);
        Assert.Equal(before + Tables(["icicle.nav", .. more]), Manifest);
        Assert.True(Registers("icicle.FootIk"));
    }
}
