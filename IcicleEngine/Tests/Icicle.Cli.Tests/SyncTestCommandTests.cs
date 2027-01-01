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
                        register: [Walker.Definition, SystemDefinition.Define("game.walk", on: CoreSchedules.Update, run: static (Query<Mut<Walker>> walkers, SystemLogger log) =>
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
        var (code, result) = await RunAsync("", "walker.Steps++; log.Info(\"A step.\");");
        Assert.True(code == 0, result.ToJsonString());
        Assert.Equal(30, (int)result["logCounts"]!["info"]!);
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

    /// <summary>Goes back a few Steps after every Step and plays them again, and gives what went wrong.</summary>
    private static async Task<string> PlayAgainAsync(IEnumerable<string[]> runs, bool checks)
    {
        var frames = Directory.CreateTempSubdirectory("icicle-sync-test-");
        var problems = new ConcurrentDictionary<string, string>();
        try
        {
            await Parallel.ForEachAsync(runs, new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (run, _) =>
            {
                using var said = new StringWriter();
                await CliApp.RunAsync(["run", .. run, "--sync-test", "3", "--adapter", "software", "--out", frames.FullName], new CliIo(said, TextWriter.Null));
                var result = JsonNode.Parse(said.ToString())!;
                if (result["syncTest"]?["differsAt"] is not null) problems[SameWorldOnEveryMachineTests.NameOf(run)] = (string)result["errors"]![0]!["message"]!;
                else if (result["syncTest"] is null || (int)result["syncTest"]!["compared"]! < 5 || (checks && !(bool)result["ok"]!)) problems[SameWorldOnEveryMachineTests.NameOf(run)] = said.ToString();
            });
        }
        finally { frames.Delete(recursive: true); }
        return string.Join('\n', problems.Select(static p => $"{p.Key}: {p.Value}"));
    }

    [Fact]
    public async Task NoTemplateOrExampleKeepsAnythingOutsideTheWorld() =>
        Assert.Equal("", await PlayAgainAsync(SameWorldOnEveryMachineTests.Runs(30).Select(static run =>
        {
            // These have tens of thousands of Entities to compare.
            if (SameWorldOnEveryMachineTests.NameOf(run) is "Orrery" or "Swarm") run[Array.IndexOf(run, "30")] = "8";
            return (string[])[.. run, "--draw-every", "1000", "--config", """icicle.render={"width":160,"height":90}"""];
        }), checks: false));

    /// <summary>What a player gets to do in it, and not only what there is at its beginning. Its checks have to hold as well.</summary>
    [Fact]
    public async Task NoExampleKeepsAnythingOutsideTheWorldWhenItIsPlayed() =>
        Assert.Equal("", await PlayAgainAsync(ExamplesAndTemplatesTests.AllProjects.Select(static project => (string)project[0])
            .Where(static project => project.StartsWith("Examples/", StringComparison.Ordinal))
            .Select(static project =>
            {
                var folder = Path.Combine(Publish.FindRepoRoot(AppContext.BaseDirectory)!, project);
                // It is for two, and has another script for one, in which the keys go to a menu that has to be drawn first.
                return project.EndsWith("LakeLights", StringComparison.Ordinal)
                    ? new[] { folder, "--script", Path.Combine(folder, "Checks", "Alone.run"), "--draw-every", "10" }
                    : [folder, "--script", Path.Combine(folder, "checks.run"), "--draw-every", "1000"];
            }), checks: true));
}
