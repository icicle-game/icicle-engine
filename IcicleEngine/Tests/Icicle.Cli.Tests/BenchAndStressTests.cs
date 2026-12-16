using System.Text.Json.Nodes;
using Icicle.Cli.Bench;
using Icicle.Core;
using Icicle.Host.Native;
using Icicle.UI;

namespace Icicle.Cli.Tests;

public sealed class BenchAndStressTests : IDisposable
{
    private readonly string _tempRoot;

    public BenchAndStressTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"icicle-bench-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        if (Directory.Exists(_tempRoot))
            Directory.Delete(_tempRoot, recursive: true);
    }

    private static async Task<(int Code, string Stdout, string Stderr)> ExecAsync(
        string[] args,
        CliAppOptions? options = null,
        CancellationToken ct = default)
    {
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var code = await CliApp.RunAsync(args, new CliIo(stdout, stderr), options, ct);
        return (code, stdout.ToString(), stderr.ToString());
    }

    private static string RepoRoot()
    {
        var root = Publish.FindRepoRoot(AppContext.BaseDirectory);
        Assert.NotNull(root);
        return root;
    }

    [Fact]
    public void BenchStatsComputesExactPercentilesAndThroughput()
    {
        double[] samples = [50.0, 10.0, 40.0, 20.0, 30.0];
        var stats = BenchStats.Compute(samples, itemsPerSample: 1_000.0);

        Assert.Equal(5, stats.Count);
        Assert.Equal(10.0, stats.MinMs, 6);
        Assert.Equal(30.0, stats.MeanMs, 6);
        Assert.Equal(30.0, stats.P50Ms, 6);
        Assert.Equal(48.0, stats.P95Ms, 6);
        Assert.Equal(49.6, stats.P99Ms, 6);
        Assert.Equal(50.0, stats.MaxMs, 6);
        Assert.Equal(150.0, stats.TotalMs, 6);
        Assert.Equal(1000.0 / 30.0, stats.SamplesPerSec, 6);
        Assert.Equal(1_000_000.0 / 30.0, stats.ItemsPerSec, 3);

        Assert.Throws<ArgumentException>(() => BenchStats.Compute([], 1.0));
        Assert.Throws<ArgumentException>(() => BenchStats.Compute([double.PositiveInfinity], 1.0));
        Assert.Throws<ArgumentOutOfRangeException>(() => BenchStats.Compute([1.0], -1.0));
    }

    [Fact]
    public void BenchReportRoundTripsJsonRendersMarkdownAndDiffsBaseline()
    {
        var baseCase = new BenchCaseResult(
            Id: "ecs.query-iterate",
            Kind: "micro",
            Category: "ecs",
            Tier: "smoke",
            Description: "Query iterate",
            Unit: "entities/s",
            ItemsPerSample: 4_000,
            Warmup: 2,
            Stats: BenchStats.Compute([10.0, 10.0, 10.0], 4_000),
            Memory: new BenchMemoryStats(AllocatedBytes: 1024, Gen0: 0, Gen1: 0, Gen2: 0, WorkingSetBytes: 64 * 1024 * 1024),
            StepSummary: null,
            GpuSummary: null,
            Counters: new Dictionary<string, double>(StringComparer.Ordinal) { ["icicle.entities"] = 4_000 },
            Notes: null);

        var curCase = baseCase with
        {
            Stats = BenchStats.Compute([8.0, 8.0, 8.0], 4_000),
            Memory = baseCase.Memory with { AllocatedBytes = 512 },
        };
        var addedCase = baseCase with { Id = "physics.jolt-pile-3d", Category = "physics" };

        var baseline = new BenchReport(
            Format: BenchReport.FormatVersion,
            TimestampUtc: "2026-12-05T10:00:00Z",
            Tier: "smoke",
            Adapter: "software",
            Executor: "single",
            Threads: 1,
            Host: new BenchHostInfo("linux", "x64", 16, ".NET 11", null, null, null),
            Cases: [baseCase]);

        var parsed = BenchReport.FromJson(baseline.ToJson());
        Assert.Equal(baseline.Format, parsed.Format);
        Assert.Equal(baseline.Tier, parsed.Tier);
        Assert.Single(parsed.Cases);
        Assert.Equal(10.0, parsed.Cases[0].Stats.P50Ms, 6);
        Assert.Equal(1024, parsed.Cases[0].Memory.AllocatedBytes);

        var current = baseline with { Cases = [curCase, addedCase] };
        var diff = BenchCompare.Diff(parsed, current);

        Assert.Single(diff.Matched);
        Assert.Equal(-2.0, diff.Matched[0].DeltaP50Ms, 6);
        Assert.Equal(-20.0, diff.Matched[0].DeltaP50Percent, 6);
        Assert.Equal(-512, diff.Matched[0].DeltaAllocatedBytes);
        Assert.Equal(["physics.jolt-pile-3d"], diff.Added);
        Assert.Empty(diff.Removed);

        var md = current.ToMarkdown(diff);
        Assert.Contains("ecs.query-iterate", md, StringComparison.Ordinal);
        Assert.Contains("-20.0%", md, StringComparison.Ordinal);
        Assert.Contains("physics.jolt-pile-3d", md, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliBenchHelpListAndInvalidFlagsBehaveDeterministically()
    {
        var (helpCode, helpOut, _) = await ExecAsync(["bench", "--help"]);
        Assert.Equal(0, helpCode);
        Assert.StartsWith("Usage: icicle bench ", helpOut, StringComparison.Ordinal);

        var (listCode, listOut, _) = await ExecAsync(["bench", "--list"]);
        Assert.Equal(0, listCode);
        var listJson = JsonNode.Parse(listOut)!.AsObject();
        Assert.True(listJson["ok"]!.GetValue<bool>());
        Assert.NotNull(listJson["suites"]);
        Assert.NotNull(listJson["templates"]);

        var (badTierCode, badTierOut, _) = await ExecAsync(["bench", "--suite", "all", "--tier", "bogus"]);
        Assert.Equal(2, badTierCode);
        Assert.False(JsonNode.Parse(badTierOut)!["ok"]!.GetValue<bool>());

        var (emptyCode, emptyOut, _) = await ExecAsync(["bench"]);
        Assert.Equal(2, emptyCode);
        Assert.False(JsonNode.Parse(emptyOut)!["ok"]!.GetValue<bool>());

        var badBaseline = Path.Combine(_tempRoot, "bad.json");
        await File.WriteAllTextAsync(badBaseline, "{not-valid-json");
        var (badCmpCode, badCmpOut, _) = await ExecAsync(["bench", "--suite", "ecs.query-iterate", "--tier", "smoke", "--warmup", "0", "--iterations", "1", "--compare", badBaseline]);
        Assert.Equal(2, badCmpCode);
        Assert.False(JsonNode.Parse(badCmpOut)!["ok"]!.GetValue<bool>());

        var (emptyAdapterCode, emptyAdapterOut, _) = await ExecAsync(["bench", "--suite", "ecs.query-iterate", "--adapter="]);
        Assert.Equal(2, emptyAdapterCode);
        Assert.Contains("--adapter must be one of software, hardware", emptyAdapterOut);

        var (zeroThreadsCode, zeroThreadsOut, _) = await ExecAsync(["bench", "--suite", "ecs.query-iterate", "--threads", "0"]);
        Assert.Equal(2, zeroThreadsCode);
        Assert.Contains("--threads must be at least 1", zeroThreadsOut);

        var (badCfgCode, badCfgOut, _) = await ExecAsync(["bench", "--suite", "ecs.query-iterate", "--config", "not-a-pair"]);
        Assert.Equal(2, badCfgCode);
        Assert.Contains("--config takes <plugin>=<JSON object>", badCfgOut);
    }

    [Fact]
    public async Task CliBenchRunsProjectWritesArtifactsAndComparesBaseline()
    {
        var gamePath = Path.Combine(_tempRoot, "Game.cs");
        await File.WriteAllTextAsync(gamePath, """
            using Icicle.Core;
            public static class Game
            {
                private static readonly SystemDefinition Spin = SystemDefinition.Define(
                    "benchtest.spin",
                    on: CoreSchedules.Update,
                    paramsMap: new() { ["q"] = SystemParam.Query([QueryTerm.Write(CoreComponents.Transform)]) },
                    run: static ctx =>
                    {
                        ctx.Query("q").ForEachChunk(static (chunk, from, to) =>
                        {
                            if (!chunk.TryGetColumn(CoreComponents.Transform, out var col)) return;
                            var floats = col.Floats;
                            for (var i = from; i < to; i++)
                                floats[i * col.StrideWords] += 0.01f;
                        });
                    });

                public static IPlugin CreatePlugin() => new PluginDefinition(
                    "benchtest",
                    requires: [TransformPlugin.Instance],
                    register: [Spin],
                    startSync: static (ctx, _) =>
                    {
                        for (var i = 0; i < 128; i++)
                            ctx.World.Spawn(CoreComponents.Transform.Init(TransformData.Identity));
                    });
            }
            """);

        var baseJson = Path.Combine(_tempRoot, "base.json");
        var outJson = Path.Combine(_tempRoot, "cur.json");
        var outMd = Path.Combine(_tempRoot, "cur.md");
        var pureOpts = new CliAppOptions { RuntimePlugins = [] };

        var (c1, s1, _) = await ExecAsync(
            ["bench", gamePath, "--tier", "smoke", "--warmup", "1", "--frames", "4", "--out", baseJson],
            pureOpts);
        Assert.Equal(0, c1);
        Assert.True(File.Exists(baseJson));
        var r1 = JsonNode.Parse(s1)!.AsObject();
        Assert.True(r1["ok"]!.GetValue<bool>());
        var cases = r1["cases"]!.AsArray();
        Assert.Single(cases);
        Assert.Equal(4, cases[0]!["stats"]!["count"]!.GetValue<int>());
        Assert.True(cases[0]!["counters"]!["icicle.entities"]!.GetValue<double>() >= 128);
        Assert.NotNull(cases[0]!["stepSummary"]);

        var (c2, s2, _) = await ExecAsync(
            ["bench", gamePath, "--tier", "smoke", "--warmup", "1", "--frames", "4", "--compare", baseJson, "--out", outJson, "--markdown", outMd],
            pureOpts);
        Assert.Equal(0, c2);
        Assert.True(File.Exists(outJson));
        Assert.True(File.Exists(outMd));
        var r2 = JsonNode.Parse(s2)!.AsObject();
        Assert.NotNull(r2["comparison"]);
        var md = await File.ReadAllTextAsync(outMd);
        Assert.Contains("Comparison vs Baseline", md, StringComparison.Ordinal);
    }

    [Fact]
    public async Task CliBenchRunsAll22MicroBenchmarksInSmokeTier()
    {
        var (listCode, listOut, _) = await ExecAsync(["bench", "--list"]);
        Assert.Equal(0, listCode);
        var listObj = JsonNode.Parse(listOut)!.AsObject();
        var suites = listObj["suites"]!.AsArray();
        Assert.Equal(22, suites.Count);

        var templates = listObj["templates"]!.AsArray();
        Assert.Equal(6, templates.Count);
        foreach (var t in templates)
            Assert.True(t!["present"]!.GetValue<bool>(), $"Missing template {t["slug"]}");

        var (runCode, runOut, _) = await ExecAsync(["bench", "--suite", "all", "--tier", "smoke", "--warmup", "0", "--iterations", "1"]);
        Assert.Equal(0, runCode);
        var runObj = JsonNode.Parse(runOut)!.AsObject();
        Assert.True(runObj["ok"]!.GetValue<bool>());
        var cases = runObj["cases"]!.AsArray();
        Assert.Equal(22, cases.Count);
        foreach (var c in cases)
        {
            Assert.Equal("smoke", c!["tier"]!.GetValue<string>());
            Assert.True(c["stats"]!["meanMs"]!.GetValue<double>() >= 0.0);
        }
    }

    [Theory]
    [InlineData("stress-ecs-geometry")]
    [InlineData("stress-particles")]
    [InlineData("stress-physics")]
    [InlineData("stress-sprites")]
    [InlineData("stress-gi-lighting")]
    [InlineData("stress-ui-animation")]
    public async Task StressTemplateCanBeScaffoldedAndPassesSmokeChecksRun(string slug)
    {
        Assert.Contains(Launch.ProjectTemplates, t => t.Slug == slug);

        var destDir = Path.Combine(_tempRoot, slug);
        var (newCode, newOut, _) = await ExecAsync(["new", destDir, "--template", slug]);
        Assert.True(newCode == 0, $"icicle new --template {slug} failed: {newOut}");
        Assert.True(File.Exists(Path.Combine(destDir, "project.icicle")));
        Assert.True(File.Exists(Path.Combine(destDir, "Src", "Game.cs")));

        var scriptPath = Path.Combine(destDir, "checks.run");
        Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");

        var (runCode, runOut, runErr) = await ExecAsync(
            ["run", destDir, "--script", scriptPath, "--adapter", "software"]);
        Assert.True(runCode == 0, $"checks.run failed for {slug} (exit {runCode}):\nOUT: {runOut}\nERR: {runErr}");
        var res = JsonNode.Parse(runOut)!.AsObject();
        Assert.True(res["ok"]!.GetValue<bool>(), $"checks.run ok=false for {slug}: {runOut}");
    }

    [Theory]
    [InlineData("hello", "Templates/Hello", "checks.run")]
    [InlineData("ui-upscale", "Templates/UiUpscale", "checks.run")]
    [InlineData("virtual-geometry", "Templates/VirtualGeometry", "checks.run")]
    [InlineData("realtime-gi", "Templates/RealtimeGi", "checks.run")]
    [InlineData("particles", "Templates/Particles", "checks.run")]
    [InlineData("glass-and-shadows", "Templates/GlassAndShadows", "checks.run")]
    [InlineData("pbr-env-probes", "Templates/PbrEnvProbes", "checks.run")]
    [InlineData("world-streaming", "Templates/WorldStreaming", "checks.run")]
    [InlineData("character-rig", "Templates/CharacterRig", "checks.run")]
    [InlineData("tidal-station", "Templates/TidalStation", "checks.run", "--config", "icicle.render={\"width\":320,\"height\":180}")]
    [InlineData("tidal-station", "Templates/TidalStation", "touch.run", "--config", "icicle.render={\"width\":320,\"height\":180}")]
    [InlineData("crowd", "Templates/Crowd", "checks.run", "--seed", "7", "--shot", "10:start", "--shot", "120:end")]
    [InlineData("orrery", "Templates/Orrery", "checks.run", "--seed", "7", "--shot", "10:start", "--shot", "120:end")]
    [InlineData("showcase", "Templates/Showcase", "checks.run", "--seed", "7", "--frames", "120", "--shot", "1:start", "--shot", "120:end")]
    [InlineData("showcase", "Templates/Showcase", "dance.run", "--seed", "7", "--shot", "30:dance-sway", "--shot", "45:dance-hop")]
    [InlineData("swarm", "Templates/Swarm", "checks.run", "--seed", "7", "--frames", "120", "--config", "icicle.render={\"width\":320,\"height\":180}", "--shot", "60:gather", "--shot", "90:scatter", "--tolerance", "0.02,0.005")]
    [InlineData("physics-pile", "Templates/PhysicsPile", "checks.run", "--seed", "7", "--frames", "120", "--config", "icicle.render={\"width\":320,\"height\":180}", "--shot", "1:stacked", "--shot", "120:struck")]
    public async Task TemplateCanBeScaffoldedAndPassesItsRunScriptAndGoldenImages(string slug, string relDir, string script, params string[] flags)
    {
        Assert.Contains(Launch.ProjectTemplates, t => t.Slug == slug);

        var destDir = Path.Combine(_tempRoot, slug);
        var (newCode, newOut, _) = await ExecAsync(["new", destDir, "--template", slug]);
        Assert.True(newCode == 0, $"icicle new --template {slug} failed: {newOut}");

        var scriptPath = Path.Combine(destDir, script);
        Assert.True(File.Exists(scriptPath), $"Missing {scriptPath}");
        // Golden Images stay out of scaffolds; a copy keeps mismatch .actual/.diff files out of the repository.
        string[] golden = [];
        if (flags.Contains("--shot"))
        {
            var goldenDir = Path.Combine(_tempRoot, "golden");
            Directory.CreateDirectory(goldenDir);
            foreach (var png in Directory.GetFiles(Path.Combine(RepoRoot(), relDir, "Golden"), "*.png"))
                File.Copy(png, Path.Combine(goldenDir, Path.GetFileName(png)));
            golden = ["--golden", goldenDir];
        }

        var (runCode, runOut, runErr) = await ExecAsync(
            ["run", destDir, "--script", scriptPath, "--adapter", "software", "--out", Path.Combine(_tempRoot, "out"), .. golden, .. flags]);
        Assert.True(runCode == 0, $"{script} failed for {slug} (exit {runCode}):\nOUT: {runOut}\nERR: {runErr}");
        Assert.True(JsonNode.Parse(runOut)!["ok"]!.GetValue<bool>(), $"{script} ok=false for {slug}: {runOut}");
    }

    [Theory]
    [InlineData("Templates/StressEcsGeometry", "stress", "stress.Config", "tier", 0)]
    [InlineData("Templates/StressParticles", "stress", "stress.Config", "tier", 0)]
    [InlineData("Templates/StressPhysics", "stress", "stress.Config", "tier", 0)]
    [InlineData("Templates/StressSprites", "stress", "stress.Config", "tier", 0)]
    [InlineData("Templates/StressGiLighting", "stress", "stress.Config", "tier", 0)]
    [InlineData("Templates/StressUiAnimation", "stress", "stress.Config", "tier", 0)]
    [InlineData("Templates/Crowd", "crowd", "crowd.Crowd", "count", 70)]
    [InlineData("Templates/Orrery", "orrery", "orrery.Orrery", "planets", 7)]
    [InlineData("Templates/Swarm", "school", "swarm.School", "count", 5000)]
    [InlineData("Templates/PhysicsPile", "pile", "pile.Pile", "count", 500)]
    public async Task TemplateReactsToArrowDownSentThroughInputSend(
        string relDir, string entity, string component, string field, int expected)
    {
        var scriptPath = Path.Combine(_tempRoot, "arrow-down.run");
        await File.WriteAllTextAsync(scriptPath, $$"""
            format = "icicle.run@1"

            [[steps]]
            frame = 2
            call = "input.send"

            [steps.params]
            events = [{ kind = "key", code = "ArrowDown" }]

            [[steps]]
            frame = 5
            call = "world.get_components"

            [steps.params]
            entity = "{{entity}}"
            components = ["{{component}}"]

            [steps.expect.components."{{component}}"]
            {{field}} = {{expected}}
            """);

        var projectDir = Path.Combine(RepoRoot(), relDir);
        var (code, stdout, stderr) = await ExecAsync(
            ["run", projectDir, "--script", scriptPath, "--adapter", "software"]);
        Assert.True(code == 0, $"{relDir} ignored ArrowDown from input.send (exit {code}):\nOUT: {stdout}\nERR: {stderr}");
    }

    private static double Difference(ReadOnlySpan<byte> a, ReadOnlySpan<byte> b)
    {
        long total = 0;
        for (int i = 0; i < a.Length; i++)
            if (i % 4 != 3) total += Math.Abs(a[i] - b[i]);
        return total / (a.Length * 0.75);
    }

    [Fact]
    public async Task TidalStationKeepsTheFacadeStableAtLowResolution()
    {
        // Warm up the temporal history, then watch the fixed facade and overhead cables for a full cycle.
        string[] shots = [.. Enumerable.Range(13, 9).SelectMany(i => new[] { "--shot", $"{i}:frame{i}" })];
        var (code, stdout, stderr) = await ExecAsync(["run", Path.Combine(RepoRoot(), "Templates/TidalStation"),
            "--adapter", "software", "--config", "icicle.render={\"width\":320,\"height\":180}",
            "--frames", "21", "--out", _tempRoot, .. shots]);
        Assert.True(code == 0, stdout + stderr);

        byte[] Frame(int i) => NativePng.Decode(File.ReadAllBytes(Path.Combine(_tempRoot, $"frame{i}.png"))).Data;
        var previous = Frame(13);
        for (int frame = 14; frame <= 21; frame++)
        {
            var current = Frame(frame);
            int topHalf = current.Length / 2;
            Assert.InRange(Difference(previous.AsSpan(0, topHalf), current.AsSpan(0, topHalf)), 0, 3);
            previous = current;
        }
    }

    [Fact]
    public async Task TidalStationRendersTheCauseway()
    {
        // Match the visitor's starting camera, then exercise the same controls as the Scene viewport.
        var project = Path.Combine(RepoRoot(), "Templates/TidalStation");
        var pickShot = Path.Combine(_tempRoot, "pick.png");
        // shortcut: the Run Result keeps no result of a script step without expect, so render.pick_rect shows only if it errors; surface script-step results to read its entities.
        var script = Path.Combine(_tempRoot, "scene.run");
        await File.WriteAllTextAsync(script, $$"""
            format = "icicle.run@1"
            [[steps]]
            frame = 2
            call = "render.set_view_override"
            [steps.params]
            transform = { translation = [0.0, 1.68, 32.0], rotation = [0.0549723, 0.0, 0.0, 0.9984879] }
            projection = { kind = "perspective", near = 0.06, far = 1800.0, fovY = 1.05 }
            [[steps]]
            frame = 3
            call = "render.set_view_mode"
            [steps.params]
            mode = "triangles"
            [[steps]]
            frame = 4
            call = "render.set_view_mode"
            [steps.params]
            mode = "clusters"
            [[steps]]
            frame = 5
            call = "render.set_view_mode"
            [steps.params]
            mode = "lod"
            [[steps]]
            frame = 6
            call = "render.set_view_mode"
            [steps.params]
            mode = "lit"
            [[steps]]
            frame = 7
            call = "render.screenshot"
            [steps.params]
            path = "{{Path.GetRelativePath(project, pickShot).Replace('\\', '/')}}"
            [[steps]]
            frame = 7
            call = "render.pick"
            [steps.params]
            x = 160
            y = 160
            [steps.expect]
            sceneId = "Causeway"
            [[steps]]
            frame = 7
            call = "render.pick_rect"
            [steps.params]
            x = 152
            y = 152
            width = 17
            height = 17
            [[steps]]
            frame = 7
            call = "world.mutate_components"
            [steps.params]
            entity = "Causeway"
            components = { "icicle.Transform" = { translation = [-3.5, -6.0, -8.5] } }
            [[steps]]
            frame = 9
            call = "render.add_window"
            [steps.params]
            window = "viewport"
            width = 320
            height = 180
            [[steps]]
            frame = 9
            call = "render.set_view_override"
            [steps.params]
            window = "viewport"
            transform = { translation = [0.0, 1.68, 32.0], rotation = [0.0549723, 0.0, 0.0, 0.9984879] }
            projection = { kind = "perspective", near = 0.06, far = 1800.0, fovY = 1.05 }
            [[steps]]
            frame = 9
            call = "render.set_enabled"
            [steps.params]
            window = "main"
            enabled = false
            [[steps]]
            frame = 10
            call = "render.view_info"
            [steps.expect]
            views = [{ path = "tide.scene", window = "viewport" }]
            """);
        var (code, stdout, stderr) = await ExecAsync(["run", project,
            "--adapter", "software", "--config", "icicle.render={\"width\":320,\"height\":180}",
            "--script", script, "--frames", "10", "--out", _tempRoot, "--shot", "1:causeway", "--shot", "2:scene",
            "--shot", "3:triangles", "--shot", "4:clusters", "--shot", "5:lod", "--shot", "6:lit", "--shot", "8:moved"]);
        // The temp directory goes with the test, so the frame the pick saw travels inside the message.
        if (code != 0)
            Assert.Fail($"{stdout}{stderr}\nFrame 7 before render.pick, PNG base64: " +
                (File.Exists(pickShot) ? Convert.ToBase64String(File.ReadAllBytes(pickShot)) : "not written"));
        byte[] Image(string name) => NativePng.Decode(File.ReadAllBytes(Path.Combine(_tempRoot, name + ".png"))).Data;
        static int Colors(byte[] data)
        {
            var colors = new HashSet<int>();
            for (int i = 0; i < data.Length; i += 4)
                colors.Add(data[i] << 16 | data[i + 1] << 8 | data[i + 2]);
            return colors.Count;
        }
        var game = Image("causeway");
        Assert.True(Colors(game) > 500);
        // Temporal jitter and moving water can change the image slightly between frames.
        Assert.InRange(Difference(game, Image("scene")), 0, 8);
        Assert.InRange(Difference(game, Image("lit")), 0, 8);
        var triangles = Image("triangles");
        var clusters = Image("clusters");
        var lod = Image("lod");
        Assert.True(Colors(triangles) > Colors(clusters));
        Assert.True(Colors(clusters) > 100);
        Assert.InRange(Colors(lod), 3, 7);
        Assert.True(Difference(game, triangles) > 8);
        Assert.True(Difference(triangles, clusters) > 8);
        Assert.True(Difference(clusters, lod) > 8);
        // Moving the road changes the foreground while the facade stays in place.
        var moved = Image("moved");
        int foreground = game.Length * 2 / 3;
        Assert.True(Difference(game.AsSpan(foreground), moved.AsSpan(foreground)) > 20);
        Assert.InRange(Difference(game.AsSpan(0, game.Length / 2), moved.AsSpan(0, moved.Length / 2)), 0, 3);
    }

    [Fact]
    public async Task UiAnimationStressPaintsEveryCardAndLabelInsideTheViewport()
    {
        await using var started = await OpenedLaunch.StartAsync(new AppLaunchInputs
        {
            GamePath = Path.Combine(RepoRoot(), "Templates/StressUiAnimation"),
            ExtraPlugins = CliEnginePlugins.Default,
        });
        var app = started.App;
        await app.Assets.SettledAsync();
        var ui = app.World.GetObjectResource<UiRuntime>(UiRuntime.Resource)!;
        var surface = ui.WindowSurface("main")!;
        var tree = surface.Tree;
        var list = new UiInstanceList();

        void Check(int nodes, int count, int width, int height, double scale = 1)
        {
            tree.Paint(list, new UiPaintTarget(width, height, scale, ui.Atlas, Surface: surface));
            Assert.Equal(nodes, tree.PaintList.Count);
            var cards = tree.PaintList.Where(e => e.Key.StartsWith("card-", StringComparison.Ordinal) && e.Node.Text is null).ToArray();
            Assert.Equal(count, cards.Length);
            foreach (var row in cards.GroupBy(e => Math.Round(e.Y, 4)))
            {
                double right = 0;
                foreach (var card in row.OrderBy(e => e.X))
                {
                    Assert.True(card.X >= right - 0.001, $"{card.Id} overlaps the preceding card");
                    right = card.X + card.Width;
                }
            }
            foreach (var e in tree.PaintList)
            {
                Assert.True(tree.CutText(e) is null, $"{e.Id} is truncated at {width} x {height} at {scale}x");
                Assert.True(e.X >= -0.001 && e.Y >= -0.001 && e.Width > 0 && e.Height > 0
                    && e.X + e.Width <= width / scale + 0.001 && e.Y + e.Height <= height / scale + 0.001,
                    $"{e.Id} {e.Rect} is outside {width} x {height} at {scale}x");
            }
            // Each card draws one box plus UNIT-0000, 60J 00% and a two-character CJK state.
            Assert.True(list.Count >= count * (1 + 9 + 6 + 2), $"Only {list.Count} instances for {count} cards");
        }

        void Step(string? code = null)
        {
            if (code is not null)
                ui.QueueInput([new KeyInputEvent("main", KeyPhase.Down, code, code), new KeyInputEvent("main", KeyPhase.Up, code, code)]);
            app.Step(1.0 / 60);
        }

        Step();
        Step("ArrowUp");
        Step("ArrowUp");
        Check(12000, 2996, 640, 360);
        Check(12000, 2996, 1280, 720);
        Check(12000, 2996, 1280, 720, 2);
        Check(12000, 2996, 320, 180);
        Step("KeyB");
        Check(12000, 2996, 720, 1280);
        Step("ArrowDown");
        Check(4000, 996, 640, 360);
        Step("ArrowDown");
        Check(1000, 246, 640, 360);
        Step("ArrowDown");
        Check(64, 14, 640, 360);
    }

    [Fact]
    public async Task CliBenchInjectsStressTierOnStressTemplate()
    {
        var (code, stdout, stderr) = await ExecAsync(
            ["bench", "--templates", "stress-sprites", "--tier", "smoke", "--warmup", "1", "--frames", "2", "--adapter", "software"]);
        Assert.True(code == 0, $"bench failed: {stdout}\n{stderr}");
        var obj = JsonNode.Parse(stdout)!.AsObject();
        Assert.True(obj["ok"]!.GetValue<bool>());
        var c = obj["cases"]!.AsArray()[0]!.AsObject();
        Assert.Equal("stress-sprites", c["id"]!.GetValue<string>());
        Assert.Equal("tier=smoke", c["notes"]!.GetValue<string>());
        Assert.Equal(2001.0, c["counters"]!["icicle.render.sprites"]!.GetValue<double>());
    }
}
