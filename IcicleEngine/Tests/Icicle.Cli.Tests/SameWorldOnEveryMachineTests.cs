using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.Intrinsics.X86;
using System.Text.Json.Nodes;

namespace Icicle.Cli.Tests;

/// <summary>
/// A processor without a fused multiply-add is the other machine that can be had on this one: the runtime then takes another path
/// through the same mathematics, as it does in a browser and in a published game.
/// </summary>
public sealed class SameWorldOnEveryMachineTests
{
    private static readonly string Root = Publish.FindRepoRoot(AppContext.BaseDirectory)!;

    /// <summary>Each Template and Example on the same walk, and each hall and load with its own script.</summary>
    internal static IEnumerable<string[]> Runs(int frames)
    {
        var walk = Path.Combine(Root, "Tests", "Icicle.Cli.Tests", "Walk.run");
        foreach (var project in ExamplesAndTemplatesTests.AllProjects)
            yield return [Path.Combine(Root, (string)project[0]), "--script", walk, "--frames", $"{frames}", "--hash-every", "30"];
        foreach (var (project, scenes) in new[] { ("FeatureGallery", "Halls"), ("Benchmark", "Scenes") })
        {
            var folder = Path.Combine(Root, "Examples", project);
            foreach (var scene in Directory.GetFiles(Path.Combine(folder, "Assets", scenes), "*.scene"))
                yield return
                [
                    folder, "--scene", $"Assets/{scenes}/{Path.GetFileName(scene)}",
                    "--script", Path.Combine(folder, "Checks", Path.GetFileNameWithoutExtension(scene) + ".run"), "--hash-every", "2",
                ];
        }
    }

    /// <summary>The project, and the hall or load.</summary>
    internal static string NameOf(string[] run) => $"{Path.GetFileName(run[0])}{(run[1] == "--scene" ? $" {Path.GetFileNameWithoutExtension(run[2])}" : "")}";

    [Fact]
    public async Task EveryProjectComesOutTheSameWithoutFusedMultiplyAdd()
    {
        var frames = Directory.CreateTempSubdirectory("icicle-same-world-");
        var problems = new ConcurrentQueue<string>();
        try
        {
            await Parallel.ForEachAsync(Runs(360), new ParallelOptions { MaxDegreeOfParallelism = 6 }, async (run, cancel) =>
            {
                string[] args = ["run", .. run, "--draw-every", "1000", "--adapter", "software", "--config", """icicle.render={"width":160,"height":90}""", "--out", frames.FullName];
                var elsewhere = HashesWithoutFmaAsync(args, cancel);
                using var said = new StringWriter();
                await CliApp.RunAsync(args, new CliIo(said, TextWriter.Null));
                var (here, there) = (HashesOf(said.ToString()), HashesOf(await elsewhere));
                var name = NameOf(run);
                if (here.Length < 5 || here.Length != there.Length) problems.Enqueue($"{name}: {here.Length} and {there.Length} hashes");
                else if (here.Zip(there).FirstOrDefault(static pair => pair.First != pair.Second) is { First: { } first }) problems.Enqueue($"{name}: differs at frame {first.Split(' ')[0]}");
            });
        }
        finally { frames.Delete(recursive: true); }
        Assert.True(problems.IsEmpty, string.Join('\n', problems));
    }

    /// <summary>Otherwise the test above would compare a machine with itself.</summary>
    [Fact]
    public async Task AGameWithTheInterpolationOfDotnetDoesNot()
    {
        if (!Fma.IsSupported) return;
        var folder = Directory.CreateTempSubdirectory("icicle-unequal-");
        try
        {
            var game = Path.Combine(folder.FullName, "Game.cs");
            await File.WriteAllTextAsync(game, """
                using Icicle.Core;

                [IcicleComponent("game.Drift")]
                public partial struct Drift { public float X; }

                public static class Game
                {
                    public static IPlugin CreatePlugin() => new PluginDefinition("game",
                        register: [Drift.Definition, SystemDefinition.Define("game.drift", on: CoreSchedules.Update, run: static (Query<Mut<Drift>> drifts) =>
                        {
                            foreach (Mut<Drift> drift in drifts) drift.Value = new Drift { X = float.Lerp(drift.Value.X, 1.1f, 0.37f) };
                        })],
                        startSync: static (ctx, _) => ctx.World.Spawn(new Drift()));
                }
                """);
            string[] args = ["run", game, "--frames", "20", "--hash-every", "1"];
            using var said = new StringWriter();
            Assert.True(await CliApp.RunAsync(args, new CliIo(said, TextWriter.Null)) == 0, said.ToString());
            Assert.NotEqual(HashesOf(said.ToString()), HashesOf(await HashesWithoutFmaAsync(args, CancellationToken.None)));
        }
        finally { folder.Delete(recursive: true); }
    }

    private static string[] HashesOf(string result) =>
        [.. JsonNode.Parse(result)!["hashes"]!.AsArray().Select(static hash => $"{hash!["frame"]} {hash["hash"]}")];

    private static async Task<string> HashesWithoutFmaAsync(string[] args, CancellationToken cancel)
    {
        var start = new ProcessStartInfo("dotnet", [Path.Combine(AppContext.BaseDirectory, "icicle.dll"), .. args]) { RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["DOTNET_EnableAVX2"] = "0"; // which the runtime switches together with FMA
        using var process = Process.Start(start)!;
        process.ErrorDataReceived += static (_, _) => { };
        process.BeginErrorReadLine();
        return await process.StandardOutput.ReadToEndAsync(cancel);
    }
}
