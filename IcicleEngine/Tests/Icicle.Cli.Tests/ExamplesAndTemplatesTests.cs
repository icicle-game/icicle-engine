using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Icicle.Host.Native;

namespace Icicle.Cli.Tests;

public sealed class ExamplesAndTemplatesTests
{
    public static TheoryData<string, string?> AllProjects => new()
    {
        { "Templates/Template2D", "ky63xbsjc3" },
        { "Templates/Template3D", "ky63xbsjc3" },
        { "Templates/StressEcsGeometry", "z6b4gw1pqd" },
        { "Templates/StressParticles", "rfabggqb87" },
        { "Templates/StressPhysics", "hpedsjpn6a" },
        { "Templates/StressSprites", "wqvat7r4jj" },
        { "Templates/StressGiLighting", "e865r7bdae" },
        { "Templates/StressUiAnimation", "m6w71afd0m" },
        { "Templates/Crowd", "p6tp7nj4rd" },
        { "Templates/GlassAndShadows", "g7s3k9m2p4" },
        { "Templates/Hello", null },
        { "Templates/CliffGate", "cg7m2k9p4a" },
        { "Templates/LanternTrail", "kt7f3m8v2c" },
        { "Templates/Orrery", "evp6skhhw0" },
        { "Templates/Particles", "bdw6bbt0c9" },
        { "Templates/PbrEnvProbes", "p8r2k6m4n9" },
        { "Templates/PhysicsPile", "rx3ejv012v" },
        { "Templates/RealtimeGi", "t6tzh71bc7" },
        { "Templates/Showcase", "w1a4hyxtyj" },
        { "Templates/Swarm", "st7v2ewyhr" },
        { "Templates/UiUpscale", "zrjyjqbm9p" },
        { "Templates/VirtualGeometry", "e832kyftpd" },
        { "Templates/WorldStreaming", "ws7m2k9p4a" },
        { "Templates/CharacterRig", "cr7m2k9p4a" },
        { "Templates/TidalStation", "ts7m2k9p4a" },
        { "Templates/NightWatch", "nw7m2k9p4a" },
        { "Templates/DawnCloister", "dc7m2k9p4a" },
    };

    private static string RepoRoot()
    {
        var root = Publish.FindRepoRoot(AppContext.BaseDirectory);
        Assert.NotNull(root);
        return root;
    }

    [Fact]
    public async Task LanternTrailHashLocatesFirstDivergentInputAcrossExecutors()
    {
        var project = Path.Combine(RepoRoot(), "Templates", "LanternTrail");
        var script = Icicle.Core.Protocol.RunScriptCodec.Read(await File.ReadAllTextAsync(Path.Combine(project, "checks.run")));
        var options = new RunOptions
        {
            Launch = new AppLaunchInputs { GamePath = project, ExecutorMode = Icicle.Core.ExecutorMode.Single },
            Script = script,
            HashEvery = 1,
        };
        var original = await HeadlessRunner.RunHeadlessAsync(options);
        Assert.True(original.Ok, string.Join(", ", original.Errors));
        var parallel = await HeadlessRunner.RunHeadlessAsync(options with { Launch = options.Launch with { ExecutorMode = Icicle.Core.ExecutorMode.Parallel, Threads = 2 } });
        Assert.True(parallel.Ok, string.Join(", ", parallel.Errors));
        Assert.Equal(original.Hashes, parallel.Hashes);
        var altered = script.Steps.Select(step =>
        {
            if (step.Frame != 11) return step;
            var parameters = step.Params!.DeepClone().AsObject();
            foreach (var key in parameters["events"]!.AsArray()) key!["code"] = "ArrowRight";
            return step with { Params = parameters };
        }).ToArray();
        var changed = await HeadlessRunner.RunHeadlessAsync(options with { Script = script with { Steps = altered } });
        var diff = await HeadlessRunner.DiffRunsAsync(original, changed);
        Assert.Equal(12, diff.Frame);
        Assert.Contains(diff.Differences!, d => d.Path.Contains("trail.Player", StringComparison.Ordinal) && d.Path.EndsWith("x", StringComparison.Ordinal));
    }


    [Fact]
    public async Task TidalStationCyclesTheEcsThreadPreferenceWhenItsLaunchTakesIt()
    {
        // A launch that takes the player's saved ECS settings adds a last menu row that cycles them for the next launch.
        var script = Icicle.Core.Protocol.RunScriptCodec.Read("""
            format = "icicle.run@1"

            [[steps]]
            frame = 2
            call = "input.send"
            [steps.params]
            events = [{ kind = "key", code = "F1", phase = "down" }, { kind = "key", code = "F1", phase = "up" }]

            [[steps]]
            frame = 4
            call = "input.send"
            [steps.params]
            events = [
                { kind = "key", code = "ArrowUp", phase = "down" },
                { kind = "key", code = "ArrowUp", phase = "up" },
                { kind = "key", code = "ArrowRight", phase = "down" },
                { kind = "key", code = "ArrowRight", phase = "up" },
            ]

            [[steps]]
            frame = 6
            call = "tide.status"
            [steps.expect]
            menu = true
            ecsPreference = "single"
            """);
        var result = await HeadlessRunner.RunHeadlessAsync(new RunOptions
        {
            Launch = new AppLaunchInputs
            {
                GamePath = Path.Combine(RepoRoot(), "Templates", "TidalStation"),
                EcsPreference = true,
                ExtraPlugins = CliEnginePlugins.Default,
                Configure = new Dictionary<string, System.Text.Json.Nodes.JsonObject>
                {
                    ["icicle.render"] = new() { ["width"] = 320, ["height"] = 180 },
                },
            },
            Script = script,
        });
        Assert.True(result.Ok, HeadlessRunner.RunResultToJson(result).ToJsonString());
    }

    [Theory]
    [InlineData("lights = [128, 8, 0, 0, 4]", "lights = [0, 0, 0, 0, 0]")]
    [InlineData("walls = [8, 162, 170, 40, 162]", "walls = [16, 16, 16, 16, 16]")]
    public async Task LanternTrailGamepadCanResumeAndRetryRejectedLevelInParallel(string from, string broken)
    {
        var temp = Directory.CreateTempSubdirectory("icicle-trail-pad-");
        try
        {
            var project = Path.Combine(temp.FullName, "Trail");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var io = new CliIo(stdout, stderr);
            var created = await CliApp.RunAsync(["new", project, "--template", "lantern-trail"], io);
            Assert.True(created == 0, stdout + stderr.ToString());
            string summit = Path.Combine(project, "Assets", "Summit.scene");
            string valid = await File.ReadAllTextAsync(summit);
            Assert.Contains(from, valid);
            await File.WriteAllTextAsync(summit, valid.Replace(from, broken));
            var steps = new List<string> { "format = \"icicle.run@1\"" };
            int frame = 1;
            void Step(string method, string section, int delay = 1)
            {
                steps.Add($"[[steps]]\nframe = {frame}\ncall = \"{method}\"\n{section}");
                frame += delay;
            }
            void Tap(Icicle.Core.GamepadButton button, int delay = 1) => Step("input.send",
                $"[steps.params]\nevents = [{{ kind=\"gamepad\", buttons={(int)button} }}, {{ kind=\"gamepad\", buttons=0 }}]", delay);
            void Walk(string path)
            {
                foreach (char move in path)
                    Tap(move switch
                    {
                        'U' => Icicle.Core.GamepadButton.DpadUp,
                        'D' => Icicle.Core.GamepadButton.DpadDown,
                        'L' => Icicle.Core.GamepadButton.DpadLeft,
                        _ => Icicle.Core.GamepadButton.DpadRight,
                    });
            }
            Tap(Icicle.Core.GamepadButton.Back, 2);
            Tap(Icicle.Core.GamepadButton.RightBumper, 2);
            Step("trail.status", "[steps.expect]\nmode = \"settings\"\nlanguage = \"zh-CN\"\ntitle = \"灯塔小径\"");
            Tap(Icicle.Core.GamepadButton.B, 2);
            Tap(Icicle.Core.GamepadButton.X, 6);
            Step("input.send", "[steps.params]\nevents = [{kind=\"focus\", focused=false}, {kind=\"focus\", focused=false}, {kind=\"focus\", focused=true}]", 2);
            Step("trail.status", "[steps.expect]\nmode = \"paused\"");
            Tap(Icicle.Core.GamepadButton.Start, 2);
            Walk("UURRRRRDRDDDLLLRRRURRU");
            frame += 6;
            Step("trail.status", "[steps.expect]\nmode = \"failed\"\nlevel = 1\nlit = 3");
            Step("asset.write", $"[steps.params]\npath = \"Assets/Summit.scene\"\ntext = {System.Text.Json.Nodes.JsonValue.Create(valid)!.ToJsonString()}", 2);
            Tap(Icicle.Core.GamepadButton.Y, 6);
            Step("trail.status", "[steps.expect]\nmode = \"playing\"\nlevel = 2\nlit = 0");
            Walk("DRRDUUURRURRRRDD");
            frame += 2;
            Step("trail.status", "[steps.expect]\nmode = \"complete\"\nlevel = 2\nlit = 3");
            var script = Path.Combine(project, "Gamepad.run");
            await File.WriteAllTextAsync(script, string.Join("\n\n", steps));
            var code = await CliApp.RunAsync(["run", project, "--adapter", "software", "--script", script,
                "--executor", "parallel", "--threads", "2", "--out", Path.Combine(temp.FullName, "frames"),
                "--config", "icicle.render={\"width\":512,\"height\":320}"], io);
            Assert.True(code == 0, stdout + stderr.ToString());
        }
        finally { temp.Delete(recursive: true); }
    }


    [Theory]
    [InlineData("lantern-trail", 9)]
    [InlineData("cliff-gate", 7)]
    [InlineData("night-watch", 10)]
    [InlineData("dawn-cloister", 9)]
    public async Task PlayableTemplateRespondsToHostInput(string template, int checks)
    {
        var temp = Directory.CreateTempSubdirectory("icicle-play-");
        try
        {
            var project = Path.Combine(temp.FullName, "Game");
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var io = new CliIo(stdout, stderr);
            var created = await CliApp.RunAsync(["new", project, "--template", template], io);
            Assert.True(created == 0, stdout + stderr.ToString());
            stdout.GetStringBuilder().Clear();
            string[] shots = template == "cliff-gate" ? ["--shot", "3:Start", "--shot", "11:Open", "--shot", "15:Raised", "--shot", "19:Undo", "--shot", "23:Reload"] : [];
            var result = await CliApp.RunAsync(["run", project, "--adapter", "software", "--script", Path.Combine(project, "checks.run"),
                "--out", Path.Combine(temp.FullName, "frames"), "--config", "icicle.render={\"width\":512,\"height\":320}", .. shots], io);
            Assert.True(result == 0, stdout + stderr.ToString());
            using var output = JsonDocument.Parse(stdout.ToString());
            var expects = output.RootElement.GetProperty("expects");
            if (shots.Length != 0)
            {
                var images = output.RootElement.GetProperty("shots");
                Assert.Equal(5, images.GetArrayLength());
                Assert.All(images.EnumerateArray(), img => Assert.False(img.GetProperty("likelyBlank").GetBoolean()));
                var pixels = images.EnumerateArray().Select(img => img.GetProperty("pixelHash").GetString()).ToArray();
                Assert.NotEqual(pixels[0], pixels[1]);
                Assert.NotEqual(pixels[1], pixels[2]);
                Assert.Equal(pixels[1], pixels[3]);
                Assert.Equal(pixels[0], pixels[4]);
            }
            Assert.Equal(checks, expects.GetArrayLength());
            Assert.All(expects.EnumerateArray(), step => Assert.True(step.GetProperty("ok").GetBoolean()));
        }
        finally { temp.Delete(recursive: true); }
    }

    [Theory]
    [MemberData(nameof(AllProjects))]
    public async Task ProjectIdsCheckPassesAndPreservesGameAssetId(string relativeDir, string? expectedGameId)
    {
        var projectDir = Path.Combine(RepoRoot(), relativeDir);
        Assert.True(Directory.Exists(projectDir), $"Missing project directory: {relativeDir}");
        Assert.True(File.Exists(Path.Combine(projectDir, "project.icicle")), $"Missing project.icicle: {relativeDir}");

        var gameCs = Path.Combine(projectDir, "Src", "Game.cs");
        var gameUid = Path.Combine(projectDir, "Src", "Game.cs.uid");
        Assert.True(File.Exists(gameCs), $"Missing Src/Game.cs: {relativeDir}");
        Assert.True(File.Exists(gameUid), $"Missing Src/Game.cs.uid: {relativeDir}");
        Assert.False(File.Exists(Path.Combine(projectDir, "Src", "game.ts")), $"Legacy Src/game.ts remains in {relativeDir}");
        Assert.False(File.Exists(Path.Combine(projectDir, "Src", "main.ts")), $"Legacy Src/main.ts remains in {relativeDir}");
        Assert.False(File.Exists(Path.Combine(projectDir, "Src", "main.ts.uid")), $"Legacy Src/main.ts.uid remains in {relativeDir}");

        if (expectedGameId is not null)
        {
            var uidText = await File.ReadAllTextAsync(gameUid);
            Assert.Contains($"id = \"{expectedGameId}\"", uidText, StringComparison.Ordinal);
        }

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await CliApp.RunAsync(["ids", projectDir, "--check"], new CliIo(stdout, stderr));
        Assert.True(code == 0, $"ids --check failed for {relativeDir} (exit {code}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");
    }

    [Fact]
    public async Task EveryTemplateHasItsOwnStorageId()
    {
        var ids = new List<string>();
        foreach (var dir in Directory.GetDirectories(Path.Combine(RepoRoot(), "Templates")))
        {
            var text = await File.ReadAllTextAsync(Path.Combine(dir, Icicle.Core.ProjectManifestCodec.FileName));
            ids.Add(Icicle.Core.ProjectManifestCodec.FromToml(text).StorageId);
        }
        Assert.Equal(ids.Count, ids.Distinct(StringComparer.Ordinal).Count());
    }

    [Theory]
    [MemberData(nameof(AllProjects))]
    public void EveryTemplateLoadsWithoutTheUsingsTheIdeCallsUnnecessary(string relativeDir, string? _)
    {
        var codeDir = Path.Combine(RepoRoot(), relativeDir, "Src");
        var copy = Directory.CreateTempSubdirectory("icicle-usings-").FullName;
        try
        {
            foreach (var file in GameSource.FilesUnder(codeDir))
            {
                var to = Path.Combine(copy, Path.GetRelativePath(codeDir, file));
                Directory.CreateDirectory(Path.GetDirectoryName(to)!);
                File.WriteAllLines(to, File.ReadLines(file).Where(static line => !Icicle.IO.GameCompileSettings.ImplicitUsings.Any(ns => line == $"using {ns};")));
            }
            var source = new GameSource(copy, Path.Combine(copy, "Game.cs"));
            using var revision = RoslynGameLoader.Load(source);
            Assert.False(string.IsNullOrWhiteSpace(revision.Plugin.Name));
            Assert.Equal("global::Game.CreatePlugin()", RoslynGameLoader.FindEntry(source).Expression);
        }
        finally
        {
            Directory.Delete(copy, recursive: true);
        }
    }

    [Theory]
    [MemberData(nameof(AllProjects))]
    public async Task CliSchemaBuildsAppWithoutGpu(string relativeDir, string? _)
    {
        var projectDir = Path.Combine(RepoRoot(), relativeDir);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await CliApp.RunAsync(["schema", projectDir], new CliIo(stdout, stderr));
        Assert.True(code == 0, $"schema failed for {relativeDir} (exit {code}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");
        Assert.Contains("\"registry\":", stdout.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("Templates/Template3D", "cube")]
    [InlineData("Templates/Template2D", "disc")]
    [InlineData("Templates/Showcase", "mascot")]
    [InlineData("Templates/RealtimeGi", "toon-mascot")]
    [InlineData("Templates/VirtualGeometry", "hero-knot")]
    public async Task SpinningEntityKeepsUnitRotationAfterManySteps(string relativeDir, string entityId)
    {
        var projectDir = Path.Combine(RepoRoot(), relativeDir);
        var saved = Path.Combine(Path.GetTempPath(), $"icicle-spin-{Guid.NewGuid():N}.scene");
        try
        {
            using var stdout = new StringWriter();
            using var stderr = new StringWriter();
            var code = await CliApp.RunAsync(
                ["run", projectDir, "--adapter", "software", "--frames", "300", "--save", saved],
                new CliIo(stdout, stderr));
            Assert.True(code == 0, $"run failed for {relativeDir} (exit {code}):\nSTDOUT: {stdout}\nSTDERR: {stderr}");

            var scene = await File.ReadAllTextAsync(saved);
            var match = Regex.Match(
                scene,
                $"id = \"{Regex.Escape(entityId)}\"(?:(?!\\[\\[entities\\]\\]).)*?rotation = \\[([^\\]]*)\\]",
                RegexOptions.Singleline);
            Assert.True(match.Success, $"No rotation saved for {entityId} in {relativeDir}:\n{scene}");
            var q = match.Groups[1].Value.Split(',').Select(v => double.Parse(v, CultureInfo.InvariantCulture)).ToArray();
            var norm = Math.Sqrt(q.Sum(v => v * v));
            Assert.True(Math.Abs(norm - 1.0) < 1e-6, $"{relativeDir} {entityId} rotation norm drifted to {norm:R}");
        }
        finally
        {
            File.Delete(saved);
        }
    }
}
