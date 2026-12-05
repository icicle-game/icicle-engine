using System.Text.Json.Nodes;
using Icicle.Cli.Bench;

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
}
