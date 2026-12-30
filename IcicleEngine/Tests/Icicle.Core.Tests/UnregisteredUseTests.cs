using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Tests;

namespace Icicle.Core.Tests;

/// <summary>What a System or a Scene names and no Plugin of the App registers is told when the App is built or the Scene is loaded.</summary>
public sealed class UnregisteredUseTests
{
    private static readonly PluginDefinition Speeds = new("typed.speeds", register: [Speed.Definition, Hit.Definition, Score.Definition, Journal.Definition]);

    private static void Assemble(SystemDefinition system, params IReadOnlyList<PluginRef> others) =>
        App.Assemble([.. others, new PluginDefinition("game", register: [system])]);

    private static BuildIssue Refusal(SystemDefinition system) => Assert.Single(Assert.Throws<AppBuildError>(() => Assemble(system)).Issues);

    public static TheoryData<SystemDefinition, string> Uses => new()
    {
        { SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Query<Speed> _) => { }), "Component \"typed.Speed\"" },
        { SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Query<Transform, With<Speed>> _) => { }), "Component \"typed.Speed\"" },
        { SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Query<Transform, Without<Speed>> _) => { }), "Component \"typed.Speed\"" },
        { SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Query<Transform, Opt<Speed>> _) => { }), "Component \"typed.Speed\"" },
        { SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Query<Transform, Changed<Speed>> _) => { }), "Component \"typed.Speed\"" },
        { SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Added<Speed> _) => { }), "Component \"typed.Speed\"" },
        { SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (ResMut<Score> _) => { }), "Resource \"typed.Score\"" },
        { SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (MessageWriter<Hit> _) => { }), "Message \"typed.Hit\"" },
    };

    [Theory]
    [MemberData(nameof(Uses), DisableDiscoveryEnumeration = true)]
    public void ASystemThatUsesWhatNoPluginRegistersIsRefused(SystemDefinition system, string what)
    {
        var issue = Assert.Single(Assert.Throws<AppBuildError>(() => Assemble(system, TransformPlugin.Instance)).Issues);
        Assert.Equal($"System \"game.walk\" uses the {what}, which no Plugin of this App registers.", issue.Message);
        Assert.Equal("game", issue.Plugin);
        Assemble(system, TransformPlugin.Instance, Speeds);
    }

    [Fact]
    public void ASystemMaySayThatItRunsWithoutSomething()
    {
        var walk = SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Query<Speed> _) => { });
        Assemble(walk.MayLack(Speed.Definition));
        Assert.Contains("typed.Speed", Refusal(walk.MayLack(Hat.Definition)).Message, StringComparison.Ordinal);
        Assemble(SystemDefinition.Define("game.note", on: CoreSchedules.Update, run: static (ResOpt<Journal> _) => { }));
    }

    [Fact]
    public void ADisabledSystemIsNotAsked() =>
        App.Assemble([new PluginDefinition("game", register:
        [
            SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Query<Speed> _) => { }),
            RegistryOverrides.Disable(SystemDefinition.Kind, "game.walk"),
        ])]);

    [Fact]
    public async Task ThePluginThatIsOffAndItsTableAreNamed()
    {
        var engine = new EnginePlugins([TransformPlugin.Instance], [Speeds]);
        AppOptions Options(string tables, params IRegistrable[] register)
        {
            var chosen = engine.Choose(new PluginDefinition("game", register: register), ProjectManifestCodec.FromToml(TestProject.Manifest() + tables));
            return new(chosen.Plugins, ExecutorMode: ExecutorMode.Single, OffPluginsOf: chosen.OffPluginsOf);
        }
        const string add = "Add [plugins.\"typed.speeds\"] to project.icicle, or turn it on in Project Settings.";

        var walk = SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Query<Speed> _) => { });
        Assert.Equal(add, Assert.Single(Assert.Throws<AppBuildError>(() => App.Create(Options("", walk))).Issues).Hint);
        await using (App.Create(Options("[plugins.\"typed.speeds\"]", walk))) { }

        await using var app = App.Create(Options(""));
        static JsonObject Scene(string id) => TomlParser.Parse($"""
            format = "icicle.scene@1"
            [components]
            "{id}" = 1
            [[entities]]
            id = "a"
            [entities.components."{id}"]
            """);
        var refusal = Assert.Throws<SceneError>(() => SceneCodec.LoadScene(app.World, Scene("typed.Speed"))).InScene("Assets/main.scene");
        Assert.Equal("Scene \"Assets/main.scene\" has \"typed.Speed\" of the Plugin \"typed.speeds\", which is not on.", refusal.Message);
        Assert.Equal(add, refusal.Hint);

        var unknown = Assert.Throws<SceneError>(() => SceneCodec.LoadScene(app.World, Scene("icicle.Transfrm"))).InScene("Assets/main.scene");
        Assert.Equal("Scene \"Assets/main.scene\" has \"icicle.Transfrm\", which no Plugin of this App registers.", unknown.Message);
        Assert.Equal("Did you mean \"icicle.Transform\"?", unknown.Hint);
    }

    [Fact]
    public async Task AResourceAtItsDefaultsInASavedSceneAsksNothingOfAnAppWithoutIt()
    {
        await using var with = App.Create(new([TransformPlugin.Instance, Speeds], ExecutorMode: ExecutorMode.Single));
        await using var without = App.Create(new([TransformPlugin.Instance], ExecutorMode: ExecutorMode.Single));
        JsonObject Saved() => SceneCodec.SaveScene(with.World).Scene.ToJson();

        Assert.NotNull(Saved()["resourceVersions"]!["typed.Score"]);
        SceneCodec.LoadScene(without.World, Saved(), SceneLoadMode.Replace);

        with.World.SetResource(new Score { Points = 4 });
        Assert.Equal("resourceVersions.typed.Score is not saved state of this App",
            Assert.Throws<SceneError>(() => SceneCodec.LoadScene(without.World, Saved(), SceneLoadMode.Replace)).Message);
    }

    [Fact]
    public async Task AnErrorTellsEveryTableThatWouldMendIt()
    {
        var hats = new PluginDefinition("typed.hats", requires: [Speeds], register: [Hat.Definition]);
        var engine = new EnginePlugins([TransformPlugin.Instance], [Speeds, hats]);
        App Build(string tables, IPlugin game)
        {
            var chosen = engine.Choose(game, ProjectManifestCodec.FromToml(TestProject.Manifest() + tables));
            return App.Create(new(chosen.Plugins, ExecutorMode: ExecutorMode.Single, OffPluginsOf: chosen.OffPluginsOf));
        }
        static IReadOnlyList<string> Mends(Action build) => EnginePlugins.ToTurnOn(new InvalidOperationException("The App did not start.", Assert.ThrowsAny<Exception>(build)));

        // One that needs another names both, whoever misses it: the code, a System or a Scene.
        Assert.Equal(["typed.hats", "typed.speeds"], Mends(() => Build("", new PluginDefinition("game", requires: [hats]))));
        var wear = SystemDefinition.Define("game.wear", on: CoreSchedules.Update, run: static (Query<Hat> _) => { });
        Assert.Equal(["typed.hats", "typed.speeds"], Mends(() => Build("", new PluginDefinition("game", register: [wear]))));
        await using var app = Build("", new PluginDefinition("game"));
        var scene = TomlParser.Parse("""
            format = "icicle.scene@1"
            [components]
            "typed.Speed" = 1
            "typed.Hat" = 1
            """);
        Assert.Equal(["typed.speeds", "typed.hats"], Mends(() => SceneCodec.LoadScene(app.World, scene)));

        // Another problem beside it stays, whatever is turned on.
        Assert.Empty(Mends(() => Build("[plugins.\"typed.hat\"]", new PluginDefinition("game", requires: [hats]))));
    }
}
