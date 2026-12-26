using System.Text.Json.Nodes;

namespace Icicle.Cli.Tests;

/// <summary>Every command that opens a Game builds it with the same engine Plugins.</summary>
public sealed class EnginePluginsTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), $"icicle-engine-plugins-{Guid.NewGuid():N}");
    private readonly string _written;

    public EnginePluginsTests()
    {
        _written = Path.Combine(_root, "registry.json");
        Directory.CreateDirectory(Path.Combine(_root, "Src"));
        Directory.CreateDirectory(Path.Combine(_root, "Assets"));
        File.WriteAllText(Path.Combine(_root, "project.icicle"), """
            format = "icicle.project@2"
            game = "icicle.script:Src/Game.cs"
            assets = "Assets"
            code = "Src"

            [settings]
            storageId = "0123456789abcdef0123456789abcdef"
            """);
        // The Game writes the ids its App registered once that App starts.
        File.WriteAllText(Path.Combine(_root, "Src", "Game.cs"), $$"""
            using System.Linq;
            using System.Text.Json.Nodes;
            using Icicle.Core;

            public static class Game
            {
                public static IPlugin CreatePlugin() => new PluginDefinition("game.registry", startSync: static (ctx, _) =>
                {
                    static JsonArray Ids<T>(IRegistry registry, RegistryKind<T> kind) where T : class, IIdentified =>
                        new([.. registry.GetEntries(kind).Select(static e => e.Id).Order(StringComparer.Ordinal).Select(static id => (JsonNode?)id)]);

                    var part = Path.Combine({{Literal(_root)}}, Path.GetRandomFileName());
                    File.WriteAllText(part, new JsonObject
                    {
                        ["components"] = Ids(ctx.Registry, ComponentDefinition.Kind),
                        ["resources"] = Ids(ctx.Registry, ResourceDefinition.Kind),
                        ["messages"] = Ids(ctx.Registry, MessageDefinition.Kind),
                    }.ToJsonString());
                    File.Move(part, {{Literal(_written)}}, overwrite: true);
                });
            }
            """);
    }

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string Literal(string text) => $"@\"{text.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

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
        Assert.Equal(printed.ToJsonString(), await File.ReadAllTextAsync(_written));
    }
}
