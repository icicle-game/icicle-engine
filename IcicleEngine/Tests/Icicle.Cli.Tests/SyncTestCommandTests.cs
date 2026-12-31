using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace Icicle.Cli.Tests;

public sealed class SyncTestCommandTests
{
    private static async Task<(int Code, JsonNode Result)> RunAsync(string kept, string use)
    {
        var folder = Directory.CreateTempSubdirectory("icicle-sync-test-");
        try
        {
            var game = Path.Combine(folder.FullName, "Game.cs");
            await File.WriteAllTextAsync(game, $$"""
                using Icicle.Core;

                [IcicleComponent("game.Walker")]
                public partial struct Walker { public int Steps; public int Stride; }

                public static class Game
                {
                    {{kept}}

                    public static IPlugin CreatePlugin() => new PluginDefinition("game",
                        register: [Walker.Definition, SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Query<Mut<Walker>> walkers) =>
                        {
                            foreach (Mut<Walker> row in walkers) { var walker = row.Value; {{use}} row.Value = walker; }
                        })],
                        startSync: static (ctx, _) => ctx.World.Spawn(new Walker()));
                }
                """);
            using var said = new StringWriter();
            var code = await CliApp.RunAsync(["run", game, "--frames", "30", "--sync-test", "4"], new CliIo(said, TextWriter.Null));
            return (code, JsonNode.Parse(said.ToString())!);
        }
        finally { folder.Delete(recursive: true); }
    }

    [Fact]
    public async Task AGameThatKeepsAllInTheWorldPasses()
    {
        var (code, result) = await RunAsync("", "walker.Steps++;");
        Assert.True(code == 0, result.ToJsonString());
        Assert.Equal("""{"compared":30,"restarts":0}""", result["syncTest"]!.ToJsonString());
    }

    [Fact]
    public async Task AFieldOfAClassIsFoundByWhatItWrites()
    {
        var (code, result) = await RunAsync("private static int _steps;", "walker.Steps++; walker.Stride = _steps++ / 5;");
        Assert.True(code == 1, result.ToJsonString());
        var error = Assert.Single(result["errors"]!.AsArray())!;
        Assert.Equal("icicle.not_the_same", (string?)error["kind"]);
        Assert.Matches(@"^Step \d+ came out different when it was played again: .*game\.Walker\.stride was \d+ and then \d+\.$", (string?)error["message"]);
        Assert.InRange((int)result["syncTest"]!["differsAt"]!, (int)result["frames"]! - 3, (int)result["frames"]!);
        Assert.EndsWith("game.Walker.stride", (string?)Assert.Single(result["syncTest"]!["differences"]!.AsArray())!["path"]);
    }

    /// <summary>What does not go back yet: bodies and characters, and the ground that <c>TerrainStream</c> keeps.</summary>
    private static readonly string[] DoNotGoBack =
        ["Benchmark Physics", "CliffGate", "FeatureGallery Ragdoll", "FeatureGallery Toon", "FeatureGallery Water", "FirstPerson", "PhysicsPile", "Platformer", "ThirdPerson"];

    [Fact]
    public async Task NoTemplateOrExampleKeepsAnythingOutsideTheWorld()
    {
        var frames = Directory.CreateTempSubdirectory("icicle-sync-test-");
        var problems = new ConcurrentDictionary<string, string>();
        try
        {
            await Parallel.ForEachAsync(SameWorldOnEveryMachineTests.Runs(30), new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (run, _) =>
            {
                using var said = new StringWriter();
                // These have tens of thousands of Entities to compare.
                if (SameWorldOnEveryMachineTests.NameOf(run) is "Orrery" or "Swarm") run[Array.IndexOf(run, "30")] = "8";
                string[] args = ["run", .. run, "--sync-test", "3", "--draw-every", "1000", "--adapter", "software", "--config", """icicle.render={"width":160,"height":90}""", "--out", frames.FullName];
                await CliApp.RunAsync(args, new CliIo(said, TextWriter.Null));
                var result = JsonNode.Parse(said.ToString())!;
                if (result["syncTest"]?["differsAt"] is not null) problems[SameWorldOnEveryMachineTests.NameOf(run)] = (string)result["errors"]![0]!["message"]!;
                else if (result["syncTest"] is null || (int)result["syncTest"]!["compared"]! < 5) problems[SameWorldOnEveryMachineTests.NameOf(run)] = said.ToString();
            });
        }
        finally { frames.Delete(recursive: true); }
        Assert.True(problems.Keys.Order(StringComparer.Ordinal).SequenceEqual(DoNotGoBack), string.Join('\n', problems.Select(static p => $"{p.Key}: {p.Value}")));
    }
}
