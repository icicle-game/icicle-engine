using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Tests;

namespace Icicle.Core.Tests;

/// <summary>Which Plugins an App of a Project gets: those of every App, and the Optional Plugins with a table in the Project Manifest.</summary>
public sealed class ProjectPluginsTests
{
    private const string Contract = "icicle.backend.physics";

    private static JsonObject Options(params (string Name, int Default)[] fields) =>
        JsonSchemaValidator.ObjectSchema(fields.ToDictionary(static f => f.Name, static f => JsonSchemaValidator.IntegerSchema(0, 100).WithDefault(f.Default)));

    private static readonly PluginDefinition Render = new("icicle.render", config: Options(("width", 10)));
    private static readonly PluginDefinition Lighting = new("icicle.lighting");
    private static readonly PluginDefinition Physics = new("icicle.physics", requires: [Contract]);
    private static readonly PluginDefinition Jolt = new("icicle.physics.jolt", provides: Contract, requires: [Physics], config: Options(("bodies", 5), ("substeps", 1)));
    private static readonly PluginDefinition Clips = new("icicle.animation");
    private static readonly PluginDefinition FootIk = new("icicle.footIk", requires: [Physics, Clips]);
    private static readonly PluginDefinition Weather = new("acme.weather", config: Options(("rain", 0)));

    private static readonly EnginePlugins Engine = new([new PluginGroup("RenderPlugins", [Render, Lighting])], [Clips, FootIk, Jolt]);

    private static PluginDefinition Game(params IReadOnlyList<PluginRef> requires) => new("game", requires: requires, optional: [Weather]);

    private static PluginResolution Resolve(string tables, IPlugin? game = null, EnginePlugins? engine = null)
    {
        var chosen = (engine ?? Engine).Choose(game ?? Game(), ProjectManifestCodec.FromToml(TestProject.Manifest() + tables), new PluginDefinition("icicle.files"));
        return PluginResolver.Resolve([App.CoreAppPlugin, .. chosen.Plugins], new PluginResolveOptions(Configure: chosen.Options));
    }

    private static string[] Ids(PluginResolution app) => [.. app.Plugins.Select(static p => p.Plugin.Name)];

    private static string Refusal(string tables, IPlugin? game = null, EnginePlugins? engine = null)
    {
        var error = Assert.Throws<AppBuildError>(() => Resolve(tables, game, engine));
        return string.Join('\n', error.Issues.Select(static i => $"{i.Message} {i.Hint}"));
    }

    [Fact]
    public void AnOptionalPluginIsOnExactlyWhenTheManifestHasATableForIt()
    {
        Assert.Equal(["icicle.app", "icicle.files", "icicle.render", "icicle.lighting", "game"], Ids(Resolve("")));
        // The Game comes last, and the contract of another comes along.
        Assert.Equal(["icicle.app", "icicle.files", "icicle.render", "icicle.lighting", "icicle.animation", "icicle.physics", "icicle.physics.jolt", "game"],
            Ids(Resolve("""
                [plugins."icicle.physics.jolt"]
                [plugins."icicle.animation"]
                """)));
        Assert.Equal(["acme.weather", "game"], Ids(Resolve("[plugins.\"acme.weather\"]"))[^2..]);
    }

    [Fact]
    public void TheKeysOfATableAreItsOptionsAndTheOthersKeepTheirDefaults()
    {
        static string ConfigOf(PluginResolution app, string id) => JsonUtil.ToCompactJson(app.Plugins.Single(p => p.Plugin.Name == id).Config);

        var app = Resolve("""
            [plugins."icicle.physics.jolt"]
            bodies = 7
            [plugins."icicle.render"]
            width = 64
            [plugins."acme.weather"]
            """);
        Assert.Equal("""{"bodies":7,"substeps":1}""", ConfigOf(app, "icicle.physics.jolt"));
        Assert.Equal("""{"width":64}""", ConfigOf(app, "icicle.render"));

        // An empty table does not take back what the code gives.
        var coded = Resolve("[plugins.\"icicle.physics.jolt\"]", Game((Jolt, new JsonObject { ["bodies"] = 9 })));
        Assert.Equal("""{"bodies":9,"substeps":1}""", ConfigOf(coded, "icicle.physics.jolt"));

        Assert.Contains("\"bodis\" is not a known property", Refusal("[plugins.\"icicle.physics.jolt\"]\nbodis = 1"));
    }

    [Theory]
    [InlineData("icicle.phisics.jolt", "project.icicle turns on the Plugin \"icicle.phisics.jolt\", which neither the engine nor the Game offers. Did you mean \"icicle.physics.jolt\"?")]
    [InlineData("icicle.physics", "project.icicle turns on the Plugin \"icicle.physics\", which neither the engine nor the Game offers. Did you mean \"icicle.physics.jolt\"?")]
    [InlineData("other", "project.icicle turns on the Plugin \"other\", which neither the engine nor the Game offers. They offer \"icicle.animation\", \"icicle.footIk\", \"icicle.physics.jolt\" and \"acme.weather\".")]
    [InlineData("icicle.lighting", "\"icicle.lighting\" is always on and has no options. Remove its table from project.icicle.")]
    [InlineData("icicle.files", "\"icicle.files\" is always on and has no options. Remove its table from project.icicle.")]
    [InlineData("icicle.app", "\"icicle.app\" is always on, and its table gives it no options. Remove its table from project.icicle.")]
    public void ATableForNoOptionalPluginIsRefused(string id, string refusal) => Assert.Equal(refusal, Refusal($"[plugins.\"{id}\"]"));

    [Fact]
    public void ATableForWhatComesWithAnotherOrTakesNoOptionsIsRefused()
    {
        Assert.Equal("\"icicle.physics\" comes with \"icicle.physics.jolt\" and has no table of its own. Remove its table from project.icicle.",
            Refusal("[plugins.\"icicle.physics\"]\n[plugins.\"icicle.physics.jolt\"]"));
        Assert.Equal("\"icicle.animation\" has no options, but project.icicle gives it \"speed\". Leave its table empty.",
            Refusal("[plugins.\"icicle.animation\"]\nspeed = 2"));
        Assert.Contains("\"plugins.icicle.animation\" must be object", Assert.Throws<IcicleError>(() => Resolve("[plugins]\n\"icicle.animation\" = true")).Message);
    }

    [Fact]
    public void WhatAPluginOrTheCodeRequiresHasToBeListedToo()
    {
        const string add = "Add [plugins.\"{0}\"] to project.icicle, or turn it on in Project Settings.";
        static string Hint(string id) => string.Format(System.Globalization.CultureInfo.InvariantCulture, add, id);

        Assert.Equal($"\"game\" requires \"icicle.physics.jolt\", which project.icicle does not turn on. {Hint("icicle.physics.jolt")}", Refusal("", Game(Jolt)));
        // Foot IK needs the clips by name and the backend by its contract.
        Assert.Equal(
            $"\"icicle.footIk\" requires \"icicle.animation\", which project.icicle does not turn on. {Hint("icicle.animation")}\n" +
            $"\"icicle.footIk\" requires \"icicle.physics.jolt\", which project.icicle does not turn on. {Hint("icicle.physics.jolt")}",
            Refusal("[plugins.\"icicle.footIk\"]"));

        // A backend of the Game's own does as well.
        var own = new PluginDefinition("acme.physics", provides: Contract);
        Assert.Contains("icicle.footIk", Ids(Resolve("[plugins.\"icicle.footIk\"]\n[plugins.\"icicle.animation\"]", Game(own))));

        Assert.Equal(["icicle.animation", "icicle.physics.jolt"], Engine.NeedsOf(FootIk, Game()));
        Assert.Equal(["icicle.physics.jolt"], Engine.NeedsOf(Game(Jolt), Game(Jolt)));
    }

    [Fact]
    public void APluginTheGameOffersMayUseWhatTheGameRegisters()
    {
        var player = ComponentDefinition.DefineTag("game.Player");
        var wind = ComponentDefinition.DefineTag("acme.Wind");
        var walk = SystemDefinition.Define("game.walk", _ => { }, on: CoreSchedules.Update);
        var storms = new PluginDefinition("acme.storms", register:
        [
            wind,
            SystemDefinition.Define("acme.blow", _ => { }, new() { ["players"] = SystemParam.Query([QueryTerm.Read(player), QueryTerm.Read(wind)]) }, on: CoreSchedules.Update, before: ["game.walk"]),
        ]);
        var game = new PluginDefinition("game", register: [player, walk], optional: [storms]);

        App.Assemble(Engine.Choose(game, ProjectManifestCodec.FromToml(TestProject.Manifest() + "[plugins.\"acme.storms\"]")).Plugins);
        Assert.Equal(["acme.Wind"], Engine.Contents(storms, game));
        Assert.Equal(["acme.storms"], Engine.Choose(game, ProjectManifestCodec.FromToml(TestProject.Manifest())).OffPluginsOf!("acme.Wind"));
    }

    [Fact]
    public void OptionsInTheManifestAndInTheCodeAreRefused() =>
        Assert.Equal("\"icicle.physics.jolt\" has options in project.icicle and in \"game\". Keep one.",
            Refusal("[plugins.\"icicle.physics.jolt\"]\nbodies = 3", Game((Jolt, new JsonObject { ["bodies"] = 9 }))));

    [Fact]
    public void ABareGameModuleGetsWhatItsCodeRequires()
    {
        var chosen = Engine.Choose(Game(Jolt), project: null);
        Assert.Equal(["icicle.app", "icicle.render", "icicle.lighting", "icicle.physics", "icicle.physics.jolt", "game"], Ids(PluginResolver.Resolve([App.CoreAppPlugin, .. chosen.Plugins])));
    }

    [Fact]
    public void APublishedGameSaysWhenItDoesNotCarryAPlugin() =>
        Assert.Equal("This build does not carry the Plugin \"icicle.footIk\". Publish the Game again.",
            Refusal("[plugins.\"icicle.footIk\"]", engine: new([Render], [Clips]) { Published = true }));

    [Fact]
    public void TheManifestKeepsItsPluginTablesWhenItIsWritten()
    {
        var text = TestProject.Manifest() + """
            [plugins."icicle.animation"]

            [plugins."icicle.physics.jolt"]
            workerThreads = 4

            """;
        var written = ProjectManifestCodec.ToToml(ProjectManifestCodec.FromToml(text));
        Assert.EndsWith("\n\n[plugins.\"icicle.animation\"]\n\n[plugins.\"icicle.physics.jolt\"]\nworkerThreads = 4\n", written, StringComparison.Ordinal);
        Assert.Null(ProjectManifestCodec.FromToml(TestProject.Manifest()).Plugins);
    }
}
