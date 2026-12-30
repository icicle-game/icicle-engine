using System.Text.Json;

namespace Icicle.Cli.Tests.Docs;

/// <summary>After every step of the tutorial there is a game that runs and does what the page says.</summary>
public sealed class TutorialTests
{
    /// <summary>What the reader has made by step N: the finished Example without the code and the Components of the later steps.</summary>
    [Theory]
    [InlineData(3, """
        [[steps]]
        frame = 2
        call = "input.send"
        [steps.params]
        events = [{ kind = "key", code = "ArrowRight", phase = "down" }]

        [[steps]]
        frame = 34
        call = "world.get_components"
        [steps.params]
        entity = "basket"
        components = ["icicle.Transform"]
        [steps.expect]
        components."icicle.Transform" = { translation = [{ "$approx" = [4.8, 0.3] }, -4.0, 0.0] }
        """)]
    [InlineData(4, """
        [[steps]]
        frame = 60
        call = "world.get_components"
        [steps.params]
        entity = "star"
        components = ["icicle.Transform"]
        [steps.expect]
        components."icicle.Transform" = { translation = [-4.0, { "$approx" = [3.0, 0.1] }, 0.0] }

        [[steps]]
        frame = 280
        call = "world.get_components"
        [steps.params]
        entity = "star-2"
        components = ["icicle.Transform"]
        [steps.expect]
        components."icicle.Transform" = { translation = [{ "$gte" = -7.0 }, { "$gte" = -6.0 }, 0.0] }
        """)]
    [InlineData(5, """
        [[steps]]
        frame = 10
        call = "world.mutate_components"
        [steps.params]
        entity = "star"
        components."icicle.Transform" = { translation = [0.0, -3.5, 0.0] }

        [[steps]]
        frame = 13
        call = "world.get_resources"
        [steps.params]
        resources = ["game.Round"]
        [steps.expect]
        resources."game.Round" = { caught = 1 }
        """)]
    [InlineData(6, """
        [[steps]]
        frame = 10
        call = "ui.tree"
        [steps.expect]
        nodes = [{ name = "Stars 0" }]
        """)]
    public async Task TheGameOfAStepPlays(int step, string checks)
    {
        var temp = Directory.CreateTempSubdirectory("icicle-tutorial-");
        try
        {
            using var output = new StringWriter();
            var project = Path.Combine(temp.FullName, "StarCatch");
            Assert.True(await CliApp.RunAsync(["new", project, "--example", "star-catch"], new CliIo(output, output)) == 0, output.ToString());
            output.GetStringBuilder().Clear();

            var code = Path.Combine(project, "Src", "Game.cs");
            File.WriteAllText(code, WrittenPages.Upto(File.ReadAllText(code), step));
            var scene = Path.Combine(project, "Assets", "Scenes", "main.scene");
            var unknown = step < 4 ? "game.Star" : "nothing";
            var tables = File.ReadAllText(scene).ReplaceLineEndings("\n").Split("\n\n").Where(table => !table.StartsWith($"[entities.components.\"{unknown}\"]", StringComparison.Ordinal));
            File.WriteAllLines(scene, string.Join("\n\n", tables).Split('\n').Where(line => !line.StartsWith($"\"{unknown}\" =", StringComparison.Ordinal) && (step >= 5 || !line.StartsWith("sound =", StringComparison.Ordinal))));

            var script = Path.Combine(temp.FullName, "step.run");
            File.WriteAllText(script, $"format = \"icicle.run@1\"\n\n{checks}\n");
            var result = await CliApp.RunAsync(["run", project, "--adapter", "software", "--script", script, "--config", "icicle.render={\"width\":256,\"height\":160}"], new CliIo(output, output));
            Assert.True(result == 0, output.ToString());
            using var report = JsonDocument.Parse(output.ToString());
            Assert.All(report.RootElement.GetProperty("expects").EnumerateArray(), expect => Assert.True(expect.GetProperty("ok").GetBoolean(), output.ToString()));
        }
        finally { temp.Delete(recursive: true); }
    }
}
