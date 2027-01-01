using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Editor;
using Icicle.Editor.I18n;
using Icicle.Editor.Inspector;
using Icicle.Render;
using Icicle.Tests;
using Icicle.UI.Icons;

namespace Icicle.Cli.Tests;

/// <summary>Every command that opens a Game builds it with the same engine Plugins: those of every App, and the Optional ones of its Project Manifest.</summary>
public sealed class EnginePluginsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"icicle-engine-plugins-{Guid.NewGuid():N}");
    private readonly string _written;

    public EnginePluginsTests()
    {
        _written = Path.Combine(_root, "registry.json");
        // The Game writes the ids its App registered once that App starts.
        TestProject.Write(_root, $$"""
            using System.Linq;
            using System.Text.Json.Nodes;
            using Icicle.Core;

            public static class Game
            {
                private static readonly SystemDefinition Last = SystemDefinition.Define("game.last", on: CoreSchedules.PostUpdate, run: static _ => { });

                public static IPlugin CreatePlugin() => new PluginDefinition("game.registry", register: [Last], startSync: static (ctx, _) =>
                {
                    static JsonArray Ids<T>(IRegistry registry, RegistryKind<T> kind) where T : class, IIdentified =>
                        new([.. registry.GetEntries(kind).Select(static e => e.Id).Order(StringComparer.Ordinal).Select(static id => (JsonNode?)id)]);

                    var part = Path.Combine({{Literal(_root)}}, Path.GetRandomFileName());
                    File.WriteAllText(part, new JsonObject
                    {
                        ["components"] = Ids(ctx.Registry, ComponentDefinition.Kind),
                        ["resources"] = Ids(ctx.Registry, ResourceDefinition.Kind),
                        ["messages"] = Ids(ctx.Registry, MessageDefinition.Kind),
                        ["systems"] = new JsonArray([.. ctx.Registry.GetEntries(SystemDefinition.Kind).Select(static e => (JsonNode?)e.Id)]),
                    }.ToJsonString());
                    File.Move(part, {{Literal(_written)}}, overwrite: true);
                });
            }
            """);
        TurnOn([.. CliEnginePlugins.Default.Optional.Select(static p => p.Name)]);
    }

    private void TurnOn(params string[] ids) =>
        File.WriteAllText(Path.Combine(_root, "project.icicle"), TestProject.Manifest("gm00000001") + string.Concat(ids.Select(static id => $"[plugins.\"{id}\"]\n")));

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Literal(string text) => $"@\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    /// <summary>
    /// The tests of each package hold the methods of its namespaces that take a number to one answer for every form of it
    /// (<see cref="ParamForms"/>). A namespace that is missing here needs such a test.
    /// </summary>
    [Fact]
    public void EveryOptionOfTheEngineIsExplainedInTheEditorWithTheWordsOfItsSchema()
    {
        var engine = CliEnginePlugins.Default;
        var options = PluginResolver.Resolve([App.CoreAppPlugin, .. engine.AlwaysOn]).Plugins.Select(static p => p.Plugin).Concat(engine.Optional)
            .SelectMany(static p => p.ConfigSchema is { } schema ? InspectorSchema.FieldsOf(schema).Where(static field => field.Shape is not GroupFieldShape).Select(field => $"{p.Name}.{field.Key}: {field.Description}") : []);
        var texts = MessageCatalog.EnUs.KeyOrder("optionHints").Select(static key => $"{key}: {MessageCatalog.EnUs.Get("optionHints", key)}");
        Assert.Equal(options.Order(StringComparer.Ordinal), texts.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void EveryAssetKindOfTheEngineHasANameInTheLanguagesOfTheEditor()
    {
        var kinds = App.Assemble([.. CliEnginePlugins.Default.AlwaysOn, .. CliEnginePlugins.Default.Optional.Select(static p => PluginRef.From(p))]).Registry
            .GetEntries(AssetKindDefinition.Kind).Select(static kind => kind.Id);
        Assert.Empty(kinds.Except(MessageCatalog.EnUs.KeyOrder("assetTypes")));
    }

    [Fact]
    public void EveryComponentAndPluginThatAnAuthorChoosesHasAnIconThatTheFontKnowsAndAName()
    {
        var engine = CliEnginePlugins.Default;
        var components = App.Assemble([.. engine.AlwaysOn, .. engine.Optional.Select(static p => PluginRef.From(p))]).Registry
            .GetEntries(ComponentDefinition.Kind).Select(static entry => entry.Value).Where(static c => c is { IsDerived: false, IsObject: false }).ToArray();
        Assert.NotEmpty(components);
        Assert.Empty(components.Where(static c => !IconCatalog.TryParse(c.Icon ?? "", out _)).Select(static c => $"{c.Id}: {c.Icon}"));
        Assert.Empty(components.Select(static c => c.Id).Except(MessageCatalog.EnUs.KeyOrder("components")));

        IPlugin[] plugins = [App.CoreAppPlugin, RenderPlugin.Plugin, .. engine.Optional];
        Assert.Empty(plugins.Where(static p => !IconCatalog.TryParse(p.Icon ?? "", out _)).Select(static p => $"{p.Name}: {p.Icon}"));
        Assert.Empty(plugins.Select(static p => p.Name).Except(MessageCatalog.EnUs.KeyOrder("plugins")));
    }

    [Fact]
    public void EveryMethodThatTakesANumberIsInANamespaceWhoseNumbersAreTestedInEveryForm()
    {
        var editor = EditorPlugin.Create(new EditorPluginOptions(Connect: static _ => static (_, _) => Task.FromResult<string?>(null)));
        var methods = App.Assemble([InspectionPlugin.Instance, .. CliEnginePlugins.Default.AlwaysOn, .. CliEnginePlugins.Default.Optional.Select(static p => PluginRef.From(p)), editor]).Registry
            .GetEntries(InspectionMethodDefinition.Kind).Select(static e => (e.Id, e.Value.ParamsSchema));
        Func<JsonFields, ValueTask<JsonNode?>> unused = static _ => default;
        var host = HostMethods.Create(new HostHandlers
        {
            Apps = unused, Project = unused, OpenProject = unused, CloseProject = unused, CreateApp = unused, DisposeApp = unused, RebuildApp = unused, ContinueApp = unused,
            Window = unused, WindowControl = unused, SetInputFocus = unused, ImportFiles = unused, Reveal = unused, OpenCode = unused, PickFiles = unused,
        }).Select(static m => (m.Id, m.ParamsSchema));
        string[] tested =
        [
            "ai", "animation", "app", "asset", "audio", "cutscene", "editor", "host", "lightmap", "log", "nav", "particles",
            "perf", "physics", "play", "render", "scene", "screen", "ui", "volume", "vrm", "world",
        ];
        var taken = methods.Concat(host).Where(static m => ParamForms.TakesNumber(m.ParamsSchema)).Select(static m => m.Id.Split('.')[0]).ToHashSet();
        Assert.Equal((string.Empty, string.Empty), (string.Join(' ', taken.Except(tested)), string.Join(' ', tested.Except(taken))));
    }

    [Theory]
    [InlineData("run", "--frames", "1")]
    [InlineData("serve")]
    [InlineData("mcp")]
    [InlineData("bench", "--tier", "smoke", "--frames", "1", "--warmup", "0")]
    [InlineData("desktop", "--headless", "--adapter", "software", "--frames", "1", "--dt", "1/60")]
    [InlineData("editor", "--serve", "--http", "0")]
    [InlineData("editor-shot", "--theme", "glacier", "--size", "320x200", "--out", "shots")]
    public async Task EveryCommandThatOpensAGameGivesItTheRegistrySchemaPrints(string command, params string[] flags)
    {
        using var schema = new StringWriter();
        Assert.Equal(0, await CliApp.RunAsync(["schema", _root], new CliIo(schema, TextWriter.Null, TextReader.Null)));
        var registry = JsonNode.Parse(schema.ToString())!["registry"]!.AsObject();
        var printed = new JsonObject();
        foreach (var kind in new[] { "components", "resources", "messages" })
            printed[kind] = new JsonArray([.. registry[kind]!.AsObject().Select(static e => (JsonNode?)e.Key)]);
        Assert.Contains("icicle.Camera", registry["components"]!.AsObject());
        Assert.Contains("icicle.Collider", registry["components"]!.AsObject());

        // A served Editor runs until it is told to stop: once it says where it listens, the Game has started.
        using var stop = new CancellationTokenSource();
        var stdout = new StringWriter();
        var stderr = new SignalLineWriter();
        if (command == "editor")
            stderr.LineWritten += line => { if (line.Contains("Serving at", StringComparison.Ordinal)) stop.Cancel(); };
        var args = flags.Select(flag => flag == "shots" ? Path.Combine(_root, flag) : flag);
        var code = await CliApp.RunAsync(
            [command, _root, .. args],
            new CliIo(stdout, stderr, TextReader.Null),
            new CliAppOptions { ConfigDir = Path.Combine(_root, "config") },
            stop.Token);

        Assert.True(code == 0, $"{stdout}{stderr.Dump()}");
        var written = JsonNode.Parse(await File.ReadAllTextAsync(_written))!.AsObject();
        written.Remove("systems", out var systems);
        Assert.Equal(printed.ToJsonString(), written.ToJsonString());

        // Where nothing else orders two Systems, the one registered later has the last word: the physics Step after the clip and
        // the particles, and the Game after all of the engine.
        string[] order = ["icicle.animation.advance", "icicle.particles.step", "icicle.physics.step", "game.last"];
        Assert.Equal(order, systems!.AsArray().Select(static id => id!.GetValue<string>()).Where(order.Contains));
    }

    [Fact]
    public async Task AnAppHasOnlyTheOptionalPluginsItsProjectTurnsOn()
    {
        async Task<string[]> ComponentsAsync()
        {
            using var schema = new StringWriter();
            Assert.Equal(0, await CliApp.RunAsync(["schema", _root], new CliIo(schema, TextWriter.Null, TextReader.Null)));
            return [.. JsonNode.Parse(schema.ToString())!["registry"]!["components"]!.AsObject().Select(static c => c.Key)];
        }
        string[] optional = ["icicle.AnimationPlayer", "icicle.AudioSource", "icicle.Collider", "icicle.NavAgent"];

        TurnOn();
        var lean = await ComponentsAsync();
        Assert.Contains("icicle.Camera", lean);
        Assert.Empty(lean.Intersect(optional));

        TurnOn("icicle.nav");
        Assert.Equal(["icicle.NavAgent"], (await ComponentsAsync()).Intersect(optional));
    }

    [Fact]
    public void EachOptionalPluginBuildsWithNothingButWhatItNeeds()
    {
        var engine = CliEnginePlugins.Default;
        var game = new PluginDefinition("game");
        Assert.All(engine.Optional, plugin => Assert.NotEmpty(engine.Contents(plugin, game)));
        Assert.All(engine.Optional, plugin =>
        {
            var needs = engine.NeedsOf(plugin, game);
            App.Assemble([.. engine.AlwaysOn, .. engine.Optional.Where(p => p == plugin || needs.Contains(p.Name)).Select(static p => PluginRef.From(p))]);
        });
        Assert.Contains("icicle.Collider", engine.Contents(engine.Optional.Single(static p => p.Name == "icicle.physics.jolt"), game));
        Assert.Equal(["icicle.animation", "icicle.physics.jolt"], engine.NeedsOf(engine.Optional.Single(static p => p.Name == "icicle.footIk"), game).Order());
        Assert.Equal(["icicle.animation"], engine.NeedsOf(engine.Optional.Single(static p => p.Name == "icicle.vrm.materials"), game));
    }

    [Fact]
    public async Task WithoutLeavesOutThePluginItNamesAndNoOther()
    {
        async Task<string?> RunAsync(params string[] without)
        {
            var stdout = new StringWriter();
            await CliApp.RunAsync(
                ["run", _root, "--frames", "1", .. without.SelectMany(static name => new[] { "--without", name })],
                new CliIo(stdout, TextWriter.Null, TextReader.Null));
            return JsonNode.Parse(stdout.ToString())!["errors"]!.AsArray().SingleOrDefault()?["message"]!.GetValue<string>();
        }
        async Task<string[]> ResourcesAsync() =>
            [.. JsonNode.Parse(await File.ReadAllTextAsync(_written))!["resources"]!.AsArray().Select(static id => id!.GetValue<string>())];

        // A Game without UI still gets the input frame.
        Assert.Null(await RunAsync("icicle.ui"));
        Assert.DoesNotContain("icicle.UiRuntime", await ResourcesAsync());
        Assert.Contains("icicle.InputFrame", await ResourcesAsync());

        // It comes with what requires it, and goes with the last of them.
        Assert.Null(await RunAsync("icicle.ui", "icicle.devConsole", "icicle.net", "icicle.input"));
        Assert.DoesNotContain("icicle.InputFrame", await ResourcesAsync());

        Assert.Contains("\"icicle.hostInput\" was removed, but \"icicle.ui\" requires it.", await RunAsync("icicle.hostInput"), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("--without", "icicle.nav", "icicle.NavAgent", "The Plugin \"icicle.nav\" registers it, but --without leaves that out.")]
    [InlineData("--config", """icicle.audio={"voices":8}""", null, "[plugins.\"icicle.audio\"]")]
    public async Task AFlagThatNamesAPluginSaysWhatWasWrongWithIt(string flag, string value, string? used, string hint)
    {
        TurnOn("icicle.nav");
        File.WriteAllText(Path.Combine(_root, "Src", "Game.cs"), """
            using Icicle.Core;
            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game", register:
                    [SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Query<Icicle.Physics.Nav.NavAgent> agents) => { })]);
            }
            """);
        var stdout = new StringWriter();
        await CliApp.RunAsync(["run", _root, "--frames", "1", flag, value], new CliIo(stdout, TextWriter.Null, TextReader.Null));
        var message = Assert.Single(JsonNode.Parse(stdout.ToString())!["errors"]!.AsArray())!.ToJsonString();
        if (used is not null) Assert.Contains(used, message, StringComparison.Ordinal);
        Assert.Contains(System.Text.Encodings.Web.JavaScriptEncoder.Default.Encode(hint), message, StringComparison.Ordinal);
    }
}
