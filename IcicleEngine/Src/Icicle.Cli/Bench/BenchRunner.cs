using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Icicle.Core;
using Icicle.Core.Protocol;
using Icicle.Gpu;
using Icicle.Host.Native;
using Icicle.IO;
using Icicle.Render.Extract;

namespace Icicle.Cli.Bench;

/// <summary>Pressure tier shared across micro-benchmarks and stress Project Templates (index 1 is reserved for each template's interactive default tier).</summary>
public enum BenchTier
{
    Smoke = 0,
    Heavy = 2,
    Extreme = 3,
}

public static class BenchTierExtensions
{
    public static string ToSlug(this BenchTier tier) => tier switch
    {
        BenchTier.Smoke => "smoke",
        BenchTier.Heavy => "heavy",
        BenchTier.Extreme => "extreme",
        _ => "smoke",
    };

    public static BenchTier Parse(string? raw)
    {
        if (string.IsNullOrEmpty(raw))
            return BenchTier.Smoke;
        return raw.ToLowerInvariant() switch
        {
            "smoke" => BenchTier.Smoke,
            "heavy" => BenchTier.Heavy,
            "extreme" => BenchTier.Extreme,
            _ => throw Launch.UsageError($"Invalid --tier \"{raw}\": expected smoke, heavy or extreme."),
        };
    }

    public static uint ToTemplateTierIndex(this BenchTier tier) => (uint)tier;
}

public sealed record BenchStats(
    int Count,
    double MinMs,
    double MeanMs,
    double P50Ms,
    double P95Ms,
    double P99Ms,
    double MaxMs,
    double TotalMs,
    double SamplesPerSec,
    double ItemsPerSec)
{
    public static BenchStats Compute(ReadOnlySpan<double> samplesMs, double itemsPerSample)
    {
        if (samplesMs.IsEmpty)
            throw new ArgumentException("At least one timing sample is required.", nameof(samplesMs));
        if (double.IsNaN(itemsPerSample) || double.IsInfinity(itemsPerSample) || itemsPerSample < 0.0)
            throw new ArgumentOutOfRangeException(nameof(itemsPerSample), "itemsPerSample must be finite and non-negative.");

        var sorted = samplesMs.ToArray();
        Array.Sort(sorted);

        double total = 0.0;
        for (var i = 0; i < sorted.Length; i++)
        {
            if (!double.IsFinite(sorted[i]) || sorted[i] < 0.0)
                throw new ArgumentException("Timing samples must be non-negative finite numbers.", nameof(samplesMs));
            total += sorted[i];
        }

        var mean = total / sorted.Length;
        var samplesPerSec = mean > 0.0 ? 1000.0 / mean : 0.0;
        var itemsPerSec = mean > 0.0 ? itemsPerSample * (1000.0 / mean) : 0.0;

        return new BenchStats(
            Count: sorted.Length,
            MinMs: sorted[0],
            MeanMs: mean,
            P50Ms: Percentile(sorted, 0.50),
            P95Ms: Percentile(sorted, 0.95),
            P99Ms: Percentile(sorted, 0.99),
            MaxMs: sorted[^1],
            TotalMs: total,
            SamplesPerSec: samplesPerSec,
            ItemsPerSec: itemsPerSec);
    }

    private static double Percentile(double[] sorted, double p)
    {
        if (sorted.Length == 1)
            return sorted[0];
        var index = p * (sorted.Length - 1);
        var lo = (int)Math.Floor(index);
        var hi = (int)Math.Ceiling(index);
        if (lo == hi)
            return sorted[lo];
        var frac = index - lo;
        return sorted[lo] + (sorted[hi] - sorted[lo]) * frac;
    }

    public JsonObject ToJson() => new()
    {
        ["count"] = Count,
        ["minMs"] = Math.Round(MinMs, 4),
        ["meanMs"] = Math.Round(MeanMs, 4),
        ["p50Ms"] = Math.Round(P50Ms, 4),
        ["p95Ms"] = Math.Round(P95Ms, 4),
        ["p99Ms"] = Math.Round(P99Ms, 4),
        ["maxMs"] = Math.Round(MaxMs, 4),
        ["totalMs"] = Math.Round(TotalMs, 4),
        ["samplesPerSec"] = Math.Round(SamplesPerSec, 3),
        ["itemsPerSec"] = Math.Round(ItemsPerSec, 3),
    };

    public static BenchStats FromJson(JsonObject obj) => new(
        Count: ReadInt(obj, "count"),
        MinMs: ReadDouble(obj, "minMs"),
        MeanMs: ReadDouble(obj, "meanMs"),
        P50Ms: ReadDouble(obj, "p50Ms"),
        P95Ms: ReadDouble(obj, "p95Ms"),
        P99Ms: ReadDouble(obj, "p99Ms"),
        MaxMs: ReadDouble(obj, "maxMs"),
        TotalMs: ReadDouble(obj, "totalMs"),
        SamplesPerSec: ReadDouble(obj, "samplesPerSec"),
        ItemsPerSec: ReadDouble(obj, "itemsPerSec"));

    private static int ReadInt(JsonObject o, string key) => o[key]?.GetValue<int>() ?? 0;
    private static double ReadDouble(JsonObject o, string key) => o[key]?.GetValue<double>() ?? 0.0;
}

public sealed record BenchMemoryStats(
    long AllocatedBytes,
    int Gen0,
    int Gen1,
    int Gen2,
    long WorkingSetBytes)
{
    public JsonObject ToJson() => new()
    {
        ["allocatedBytes"] = AllocatedBytes,
        ["gen0"] = Gen0,
        ["gen1"] = Gen1,
        ["gen2"] = Gen2,
        ["workingSetBytes"] = WorkingSetBytes,
    };

    public static BenchMemoryStats FromJson(JsonObject obj) => new(
        AllocatedBytes: obj["allocatedBytes"]?.GetValue<long>() ?? 0L,
        Gen0: obj["gen0"]?.GetValue<int>() ?? 0,
        Gen1: obj["gen1"]?.GetValue<int>() ?? 0,
        Gen2: obj["gen2"]?.GetValue<int>() ?? 0,
        WorkingSetBytes: obj["workingSetBytes"]?.GetValue<long>() ?? 0L);
}

public sealed record BenchSystemTiming(string Name, double MeanMs, double MaxMs)
{
    public JsonObject ToJson() => new()
    {
        ["name"] = Name,
        ["meanMs"] = Math.Round(MeanMs, 4),
        ["maxMs"] = Math.Round(MaxMs, 4),
    };

    public static BenchSystemTiming FromJson(JsonObject obj) => new(
        Name: obj["name"]?.GetValue<string>() ?? string.Empty,
        MeanMs: obj["meanMs"]?.GetValue<double>() ?? 0.0,
        MaxMs: obj["maxMs"]?.GetValue<double>() ?? 0.0);
}

public sealed record BenchStepSummary(
    double MeanWallMs,
    double MeanCriticalPathMs,
    double MeanConcurrency,
    IReadOnlyList<BenchSystemTiming> TopSystems)
{
    public JsonObject ToJson()
    {
        var arr = new JsonArray();
        foreach (var s in TopSystems)
            arr.Add((JsonNode)s.ToJson());
        return new JsonObject
        {
            ["meanWallMs"] = Math.Round(MeanWallMs, 4),
            ["meanCriticalPathMs"] = Math.Round(MeanCriticalPathMs, 4),
            ["meanConcurrency"] = Math.Round(MeanConcurrency, 3),
            ["topSystems"] = arr,
        };
    }

    public static BenchStepSummary FromJson(JsonObject obj)
    {
        var list = new List<BenchSystemTiming>();
        if (obj["topSystems"] is JsonArray arr)
        {
            foreach (var n in arr)
            {
                if (n is JsonObject so)
                    list.Add(BenchSystemTiming.FromJson(so));
            }
        }
        return new BenchStepSummary(
            MeanWallMs: obj["meanWallMs"]?.GetValue<double>() ?? 0.0,
            MeanCriticalPathMs: obj["meanCriticalPathMs"]?.GetValue<double>() ?? 0.0,
            MeanConcurrency: obj["meanConcurrency"]?.GetValue<double>() ?? 0.0,
            TopSystems: list);
    }
}

public sealed record BenchGpuPassTiming(string Id, string Feature, double MeanMs, double MaxMs)
{
    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["feature"] = Feature,
        ["meanMs"] = Math.Round(MeanMs, 4),
        ["maxMs"] = Math.Round(MaxMs, 4),
    };

    public static BenchGpuPassTiming FromJson(JsonObject obj) => new(
        Id: obj["id"]?.GetValue<string>() ?? string.Empty,
        Feature: obj["feature"]?.GetValue<string>() ?? string.Empty,
        MeanMs: obj["meanMs"]?.GetValue<double>() ?? 0.0,
        MaxMs: obj["maxMs"]?.GetValue<double>() ?? 0.0);
}

public sealed record BenchGpuSummary(
    int TimedFrames,
    double MeanMs,
    double P50Ms,
    double P95Ms,
    bool Quantized,
    string? Unavailable,
    IReadOnlyList<BenchGpuPassTiming> TopPasses)
{
    public JsonObject ToJson()
    {
        var arr = new JsonArray();
        foreach (var p in TopPasses)
            arr.Add((JsonNode)p.ToJson());
        var obj = new JsonObject
        {
            ["timedFrames"] = TimedFrames,
            ["meanMs"] = Math.Round(MeanMs, 4),
            ["p50Ms"] = Math.Round(P50Ms, 4),
            ["p95Ms"] = Math.Round(P95Ms, 4),
            ["quantized"] = Quantized,
            ["topPasses"] = arr,
        };
        if (Unavailable is not null)
            obj["unavailable"] = Unavailable;
        return obj;
    }

    public static BenchGpuSummary FromJson(JsonObject obj)
    {
        var passes = new List<BenchGpuPassTiming>();
        if (obj["topPasses"] is JsonArray arr)
        {
            foreach (var n in arr)
            {
                if (n is JsonObject po)
                    passes.Add(BenchGpuPassTiming.FromJson(po));
            }
        }
        return new BenchGpuSummary(
            TimedFrames: obj["timedFrames"]?.GetValue<int>() ?? 0,
            MeanMs: obj["meanMs"]?.GetValue<double>() ?? 0.0,
            P50Ms: obj["p50Ms"]?.GetValue<double>() ?? 0.0,
            P95Ms: obj["p95Ms"]?.GetValue<double>() ?? 0.0,
            Quantized: obj["quantized"]?.GetValue<bool>() ?? false,
            Unavailable: obj["unavailable"]?.GetValue<string>(),
            TopPasses: passes);
    }
}

public sealed record BenchHostInfo(
    string Os,
    string Arch,
    int LogicalCores,
    string Runtime,
    string? GpuVendor,
    string? GpuDevice,
    string? GpuTier)
{
    public static BenchHostInfo Current(string? gpuVendor = null, string? gpuDevice = null, string? gpuTier = null) =>
        new(
            Os: Publish.PlatformSlug(),
            Arch: Publish.ArchSlug(),
            LogicalCores: Environment.ProcessorCount,
            Runtime: RuntimeInformation.FrameworkDescription,
            GpuVendor: gpuVendor,
            GpuDevice: gpuDevice,
            GpuTier: gpuTier);

    public JsonObject ToJson()
    {
        var obj = new JsonObject
        {
            ["os"] = Os,
            ["arch"] = Arch,
            ["logicalCores"] = LogicalCores,
            ["runtime"] = Runtime,
        };
        if (!string.IsNullOrEmpty(GpuVendor)) obj["gpuVendor"] = GpuVendor;
        if (!string.IsNullOrEmpty(GpuDevice)) obj["gpuDevice"] = GpuDevice;
        if (!string.IsNullOrEmpty(GpuTier)) obj["gpuTier"] = GpuTier;
        return obj;
    }

    public static BenchHostInfo FromJson(JsonObject obj) => new(
        Os: obj["os"]?.GetValue<string>() ?? string.Empty,
        Arch: obj["arch"]?.GetValue<string>() ?? string.Empty,
        LogicalCores: obj["logicalCores"]?.GetValue<int>() ?? 0,
        Runtime: obj["runtime"]?.GetValue<string>() ?? string.Empty,
        GpuVendor: obj["gpuVendor"]?.GetValue<string>(),
        GpuDevice: obj["gpuDevice"]?.GetValue<string>(),
        GpuTier: obj["gpuTier"]?.GetValue<string>());
}

public sealed record BenchCaseResult(
    string Id,
    string Kind,
    string Category,
    string Tier,
    string Description,
    string Unit,
    double ItemsPerSample,
    int Warmup,
    BenchStats Stats,
    BenchMemoryStats Memory,
    BenchStepSummary? StepSummary,
    BenchGpuSummary? GpuSummary,
    IReadOnlyDictionary<string, double> Counters,
    string? Notes)
{
    public JsonObject ToJson()
    {
        var countersObj = new JsonObject();
        foreach (var kv in Counters.OrderBy(static k => k.Key, StringComparer.Ordinal))
            countersObj[kv.Key] = Math.Round(kv.Value, 4);

        var obj = new JsonObject
        {
            ["id"] = Id,
            ["kind"] = Kind,
            ["category"] = Category,
            ["tier"] = Tier,
            ["description"] = Description,
            ["unit"] = Unit,
            ["itemsPerSample"] = ItemsPerSample,
            ["warmup"] = Warmup,
            ["stats"] = Stats.ToJson(),
            ["memory"] = Memory.ToJson(),
            ["counters"] = countersObj,
        };
        if (StepSummary is not null) obj["stepSummary"] = StepSummary.ToJson();
        if (GpuSummary is not null) obj["gpuSummary"] = GpuSummary.ToJson();
        if (!string.IsNullOrEmpty(Notes)) obj["notes"] = Notes;
        return obj;
    }

    public static BenchCaseResult FromJson(JsonObject obj)
    {
        var counters = new Dictionary<string, double>(StringComparer.Ordinal);
        if (obj["counters"] is JsonObject co)
        {
            foreach (var kv in co)
            {
                if (kv.Value is not null)
                    counters[kv.Key] = kv.Value.GetValue<double>();
            }
        }
        return new BenchCaseResult(
            Id: obj["id"]?.GetValue<string>() ?? string.Empty,
            Kind: obj["kind"]?.GetValue<string>() ?? "micro",
            Category: obj["category"]?.GetValue<string>() ?? string.Empty,
            Tier: obj["tier"]?.GetValue<string>() ?? "smoke",
            Description: obj["description"]?.GetValue<string>() ?? string.Empty,
            Unit: obj["unit"]?.GetValue<string>() ?? "ops/s",
            ItemsPerSample: obj["itemsPerSample"]?.GetValue<double>() ?? 1.0,
            Warmup: obj["warmup"]?.GetValue<int>() ?? 0,
            Stats: BenchStats.FromJson(obj["stats"]?.AsObject() ?? new JsonObject()),
            Memory: BenchMemoryStats.FromJson(obj["memory"]?.AsObject() ?? new JsonObject()),
            StepSummary: obj["stepSummary"] is JsonObject ss ? BenchStepSummary.FromJson(ss) : null,
            GpuSummary: obj["gpuSummary"] is JsonObject gs ? BenchGpuSummary.FromJson(gs) : null,
            Counters: counters,
            Notes: obj["notes"]?.GetValue<string>());
    }
}

public sealed record BenchComparisonRow(
    string Id,
    double BaseP50Ms,
    double CurrentP50Ms,
    double DeltaP50Ms,
    double DeltaP50Percent,
    double BaseP95Ms,
    double CurrentP95Ms,
    long BaseAllocatedBytes,
    long CurrentAllocatedBytes,
    long DeltaAllocatedBytes)
{
    public JsonObject ToJson() => new()
    {
        ["id"] = Id,
        ["baseP50Ms"] = Math.Round(BaseP50Ms, 4),
        ["currentP50Ms"] = Math.Round(CurrentP50Ms, 4),
        ["deltaP50Ms"] = Math.Round(DeltaP50Ms, 4),
        ["deltaP50Percent"] = Math.Round(DeltaP50Percent, 2),
        ["baseP95Ms"] = Math.Round(BaseP95Ms, 4),
        ["currentP95Ms"] = Math.Round(CurrentP95Ms, 4),
        ["baseAllocatedBytes"] = BaseAllocatedBytes,
        ["currentAllocatedBytes"] = CurrentAllocatedBytes,
        ["deltaAllocatedBytes"] = DeltaAllocatedBytes,
    };
}

public sealed record BenchComparison(
    IReadOnlyList<BenchComparisonRow> Matched,
    IReadOnlyList<string> Added,
    IReadOnlyList<string> Removed)
{
    public JsonObject ToJson()
    {
        var rows = new JsonArray();
        foreach (var r in Matched) rows.Add((JsonNode)r.ToJson());
        var added = new JsonArray();
        foreach (var a in Added) added.Add((JsonNode)a);
        var removed = new JsonArray();
        foreach (var rem in Removed) removed.Add((JsonNode)rem);
        return new JsonObject
        {
            ["matched"] = rows,
            ["added"] = added,
            ["removed"] = removed,
        };
    }
}

public static class BenchCompare
{
    public static BenchComparison Diff(BenchReport baseline, BenchReport current)
    {
        var baseMap = new Dictionary<string, BenchCaseResult>(StringComparer.Ordinal);
        foreach (var c in baseline.Cases)
            baseMap[c.Id] = c;

        var curIds = new HashSet<string>(StringComparer.Ordinal);
        var matched = new List<BenchComparisonRow>();
        var added = new List<string>();

        foreach (var cur in current.Cases)
        {
            curIds.Add(cur.Id);
            if (!baseMap.TryGetValue(cur.Id, out var prev))
            {
                added.Add(cur.Id);
                continue;
            }
            var delta = cur.Stats.P50Ms - prev.Stats.P50Ms;
            var pct = prev.Stats.P50Ms > 0.0 ? (delta / prev.Stats.P50Ms) * 100.0 : 0.0;
            matched.Add(new BenchComparisonRow(
                Id: cur.Id,
                BaseP50Ms: prev.Stats.P50Ms,
                CurrentP50Ms: cur.Stats.P50Ms,
                DeltaP50Ms: delta,
                DeltaP50Percent: pct,
                BaseP95Ms: prev.Stats.P95Ms,
                CurrentP95Ms: cur.Stats.P95Ms,
                BaseAllocatedBytes: prev.Memory.AllocatedBytes,
                CurrentAllocatedBytes: cur.Memory.AllocatedBytes,
                DeltaAllocatedBytes: cur.Memory.AllocatedBytes - prev.Memory.AllocatedBytes));
        }

        var removed = baseline.Cases
            .Where(c => !curIds.Contains(c.Id))
            .Select(static c => c.Id)
            .ToArray();

        return new BenchComparison(matched, added, removed);
    }
}

public sealed record BenchReport(
    string Format,
    string TimestampUtc,
    string Tier,
    string Adapter,
    string Executor,
    int? Threads,
    BenchHostInfo Host,
    IReadOnlyList<BenchCaseResult> Cases)
{
    public const string FormatVersion = "icicle.bench@1";

    public JsonObject ToJson(BenchComparison? comparison = null)
    {
        var arr = new JsonArray();
        foreach (var c in Cases)
            arr.Add((JsonNode)c.ToJson());

        var obj = new JsonObject
        {
            ["ok"] = true,
            ["format"] = Format,
            ["timestampUtc"] = TimestampUtc,
            ["tier"] = Tier,
            ["adapter"] = Adapter,
            ["executor"] = Executor,
            ["host"] = Host.ToJson(),
            ["cases"] = arr,
        };
        if (Threads is int t) obj["threads"] = t;
        if (comparison is not null) obj["comparison"] = comparison.ToJson();
        return obj;
    }

    public static BenchReport FromJson(JsonObject obj)
    {
        var list = new List<BenchCaseResult>();
        if (obj["cases"] is JsonArray arr)
        {
            foreach (var n in arr)
            {
                if (n is JsonObject co)
                    list.Add(BenchCaseResult.FromJson(co));
            }
        }
        return new BenchReport(
            Format: obj["format"]?.GetValue<string>() ?? FormatVersion,
            TimestampUtc: obj["timestampUtc"]?.GetValue<string>() ?? string.Empty,
            Tier: obj["tier"]?.GetValue<string>() ?? "smoke",
            Adapter: obj["adapter"]?.GetValue<string>() ?? "software",
            Executor: obj["executor"]?.GetValue<string>() ?? "auto",
            Threads: obj["threads"]?.GetValue<int>(),
            Host: BenchHostInfo.FromJson(obj["host"]?.AsObject() ?? new JsonObject()),
            Cases: list);
    }

    public string ToMarkdown(BenchComparison? comparison = null)
    {
        var ci = CultureInfo.InvariantCulture;
        var sb = new StringBuilder(2048);
        sb.AppendLine("# Icicle Engine Benchmark Report");
        sb.AppendLine();
        sb.AppendLine(string.Create(ci, $"- **Timestamp (UTC)**: `{TimestampUtc}`"));
        sb.AppendLine(string.Create(ci, $"- **Tier**: `{Tier}` | **Adapter**: `{Adapter}` | **Executor**: `{Executor}`{(Threads is int t ? $" ({t} workers)" : string.Empty)}"));
        sb.AppendLine(string.Create(ci, $"- **Host**: `{Host.Os}/{Host.Arch}`, `{Host.LogicalCores}` logical cores, `{Host.Runtime}`"));
        if (!string.IsNullOrEmpty(Host.GpuDevice))
            sb.AppendLine(string.Create(ci, $"- **GPU**: `{Host.GpuDevice}` ({Host.GpuVendor ?? "unknown"}, tier `{Host.GpuTier ?? "?"}`)"));
        sb.AppendLine();

        var micro = Cases.Where(static c => c.Kind == "micro").ToArray();
        if (micro.Length > 0)
        {
            sb.AppendLine("## Subsystem Micro-Benchmarks");
            sb.AppendLine();
            sb.AppendLine("| Case | Cat | N | Mean (ms) | P50 (ms) | P95 (ms) | P99 (ms) | Throughput | Alloc (MiB) | GC (0/1/2) |");
            sb.AppendLine("| --- | --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");
            foreach (var c in micro)
            {
                var allocMb = c.Memory.AllocatedBytes / (1024.0 * 1024.0);
                var throughput = string.Create(ci, $"{FormatRate(c.Stats.ItemsPerSec)} {c.Unit}");
                sb.AppendLine(string.Create(ci,
                    $"| `{c.Id}` | {c.Category} | {c.Stats.Count} | {c.Stats.MeanMs:F3} | {c.Stats.P50Ms:F3} | {c.Stats.P95Ms:F3} | {c.Stats.P99Ms:F3} | {throughput} | {allocMb:F2} | {c.Memory.Gen0}/{c.Memory.Gen1}/{c.Memory.Gen2} |"));
            }
            sb.AppendLine();
        }

        var projects = Cases.Where(static c => c.Kind != "micro").ToArray();
        if (projects.Length > 0)
        {
            sb.AppendLine("## Project Template Stress Benchmarks");
            sb.AppendLine();
            sb.AppendLine("| Project | Frames | Mean (ms) | P50 (ms) | P95 (ms) | P99 (ms) | FPS | GPU P50 (ms) | Alloc (MiB) | RSS (MiB) | Notes |");
            sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | ---: | --- |");
            foreach (var c in projects)
            {
                var allocMb = c.Memory.AllocatedBytes / (1024.0 * 1024.0);
                var rssMb = c.Memory.WorkingSetBytes / (1024.0 * 1024.0);
                var gpuText = c.GpuSummary is { TimedFrames: > 0 } g
                    ? string.Create(ci, $"{g.P50Ms:F3}{(g.Quantized ? "q" : string.Empty)}")
                    : (c.GpuSummary?.Unavailable ?? "-");
                sb.AppendLine(string.Create(ci,
                    $"| `{c.Id}` | {c.Stats.Count} | {c.Stats.MeanMs:F3} | {c.Stats.P50Ms:F3} | {c.Stats.P95Ms:F3} | {c.Stats.P99Ms:F3} | {c.Stats.SamplesPerSec:F1} | {gpuText} | {allocMb:F2} | {rssMb:F1} | {c.Notes ?? string.Empty} |"));
            }
            sb.AppendLine();

            foreach (var c in projects)
            {
                if (c.StepSummary is null && c.GpuSummary is null && c.Counters.Count == 0)
                    continue;
                sb.AppendLine(string.Create(ci, $"### `{c.Id}` Details"));
                if (c.Counters.Count > 0)
                {
                    var pairs = c.Counters.OrderBy(static k => k.Key, StringComparer.Ordinal)
                        .Select(k => string.Create(ci, $"`{k.Key}={k.Value:G6}`"));
                    sb.AppendLine($"- Counters: {string.Join(", ", pairs)}");
                }
                if (c.StepSummary is { } ss)
                {
                    sb.AppendLine(string.Create(ci,
                        $"- Step Profile: wall `{ss.MeanWallMs:F3} ms`, critical path `{ss.MeanCriticalPathMs:F3} ms`, concurrency `{ss.MeanConcurrency:F2}x`"));
                    if (ss.TopSystems.Count > 0)
                    {
                        var tops = ss.TopSystems.Select(s => string.Create(ci, $"`{s.Name}` {s.MeanMs:F3} ms"));
                        sb.AppendLine($"- Top Systems: {string.Join(", ", tops)}");
                    }
                }
                if (c.GpuSummary is { TopPasses.Count: > 0 } gs)
                {
                    var tops = gs.TopPasses.Select(p => string.Create(ci, $"`{p.Id}` {p.MeanMs:F3} ms"));
                    sb.AppendLine($"- Top GPU Passes: {string.Join(", ", tops)}");
                }
                sb.AppendLine();
            }
        }

        if (comparison is not null)
        {
            sb.AppendLine("## Comparison vs Baseline");
            sb.AppendLine();
            sb.AppendLine("| Case | Base P50 (ms) | Cur P50 (ms) | Delta (ms) | Delta (%) | Alloc Delta (KiB) |");
            sb.AppendLine("| --- | ---: | ---: | ---: | ---: | ---: |");
            foreach (var r in comparison.Matched)
            {
                var sign = r.DeltaP50Ms > 0 ? "+" : string.Empty;
                var pctSign = r.DeltaP50Percent > 0 ? "+" : string.Empty;
                var allocKb = r.DeltaAllocatedBytes / 1024.0;
                var allocSign = allocKb > 0 ? "+" : string.Empty;
                sb.AppendLine(string.Create(ci,
                    $"| `{r.Id}` | {r.BaseP50Ms:F3} | {r.CurrentP50Ms:F3} | {sign}{r.DeltaP50Ms:F3} | {pctSign}{r.DeltaP50Percent:F1}% | {allocSign}{allocKb:F1} |"));
            }
            if (comparison.Added.Count > 0)
                sb.AppendLine(string.Create(ci, $"\n- Added: {string.Join(", ", comparison.Added.Select(static x => $"`{x}`"))}"));
            if (comparison.Removed.Count > 0)
                sb.AppendLine(string.Create(ci, $"- Removed: {string.Join(", ", comparison.Removed.Select(static x => $"`{x}`"))}"));
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string FormatRate(double v)
    {
        var ci = CultureInfo.InvariantCulture;
        if (v >= 1_000_000_000.0) return string.Create(ci, $"{v / 1_000_000_000.0:F2}G");
        if (v >= 1_000_000.0) return string.Create(ci, $"{v / 1_000_000.0:F2}M");
        if (v >= 1_000.0) return string.Create(ci, $"{v / 1_000.0:F2}K");
        return string.Create(ci, $"{v:F2}");
    }
}

public sealed record MicroBenchmarkSpec(
    string Id,
    string Category,
    string Description,
    string Unit,
    string SmokeScale,
    string HeavyScale,
    string ExtremeScale,
    Func<BenchTier, int?, int?, int?, CancellationToken, BenchCaseResult> Run);

public static class BenchMeasure
{
    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

    public static BenchCaseResult RunLoop(
        MicroBenchmarkSpec spec,
        BenchTier tier,
        int defaultWarmup,
        int defaultIterations,
        int? warmupOverride,
        int? iterationsOverride,
        double itemsPerSample,
        Action<int> step,
        IReadOnlyDictionary<string, double>? counters = null,
        string? notes = null,
        CancellationToken ct = default)
    {
        var warmup = warmupOverride ?? defaultWarmup;
        var iterations = Math.Max(1, iterationsOverride ?? defaultIterations);

        for (var w = 0; w < warmup; w++)
        {
            ct.ThrowIfCancellationRequested();
            step(-(warmup - w));
        }

        var g0Before = GC.CollectionCount(0);
        var g1Before = GC.CollectionCount(1);
        var g2Before = GC.CollectionCount(2);
        var allocBefore = GC.GetTotalAllocatedBytes(precise: false);

        var samples = new double[iterations];
        for (var i = 0; i < iterations; i++)
        {
            ct.ThrowIfCancellationRequested();
            var t0 = Stopwatch.GetTimestamp();
            step(i);
            var t1 = Stopwatch.GetTimestamp();
            samples[i] = (t1 - t0) * TicksToMs;
        }

        var allocDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBefore);
        var mem = new BenchMemoryStats(
            AllocatedBytes: allocDelta,
            Gen0: GC.CollectionCount(0) - g0Before,
            Gen1: GC.CollectionCount(1) - g1Before,
            Gen2: GC.CollectionCount(2) - g2Before,
            WorkingSetBytes: Environment.WorkingSet);

        return new BenchCaseResult(
            Id: spec.Id,
            Kind: "micro",
            Category: spec.Category,
            Tier: tier.ToSlug(),
            Description: spec.Description,
            Unit: spec.Unit,
            ItemsPerSample: itemsPerSample,
            Warmup: warmup,
            Stats: BenchStats.Compute(samples, itemsPerSample),
            Memory: mem,
            StepSummary: null,
            GpuSummary: null,
            Counters: counters ?? new Dictionary<string, double>(StringComparer.Ordinal),
            Notes: notes);
    }
}

public static partial class MicroBenchmarkRegistry
{
    public static IReadOnlyList<MicroBenchmarkSpec> All { get; } = BuildAll();

    static partial void AddCoreBenchmarks(List<MicroBenchmarkSpec> list);
    static partial void AddSubsystemBenchmarks(List<MicroBenchmarkSpec> list);

    private static MicroBenchmarkSpec[] BuildAll()
    {
        var list = new List<MicroBenchmarkSpec>(24);
        AddCoreBenchmarks(list);
        AddSubsystemBenchmarks(list);
        return [.. list];
    }

    public static IReadOnlyList<MicroBenchmarkSpec> Select(IReadOnlyList<string> selectors)
    {
        var picked = new List<MicroBenchmarkSpec>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in selectors)
        {
            foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(token, "all", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var s in All)
                    {
                        if (seen.Add(s.Id)) picked.Add(s);
                    }
                    continue;
                }

                var matchedAny = false;
                foreach (var s in All)
                {
                    if (string.Equals(s.Id, token, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(s.Category, token, StringComparison.OrdinalIgnoreCase) ||
                        s.Id.StartsWith($"{token}.", StringComparison.OrdinalIgnoreCase))
                    {
                        matchedAny = true;
                        if (seen.Add(s.Id)) picked.Add(s);
                    }
                }
                if (!matchedAny)
                    throw Launch.UsageError($"Unknown micro-benchmark suite \"{token}\". Run `icicle bench --list` to inspect available ids.");
            }
        }
        return picked;
    }
}

public static class StressTemplateCatalog
{
    public static IReadOnlyList<(string Slug, string Directory, string Focus)> All { get; } =
    [
        ("stress-ecs-geometry", "Templates/StressEcsGeometry", "Virtual Geometry Cluster DAG, HZB, Visibility Buffer, 16 Draw Buckets, 256 dynamic lights"),
        ("stress-particles", "Templates/StressParticles", "Million-scale GPU VFX particles, sub-emitters, 64 Force Fields, Global SDF collision"),
        ("stress-physics", "Templates/StressPhysics", "Jolt 3D rigid body tower collapse, sensors, CCD volley, high-frequency Physics Queries"),
        ("stress-sprites", "Templates/StressSprites", "500k 2D Sprite Pool, 4-layer dynamic Sort Key & Sorting.order buckets, parallel spatial boids"),
        ("stress-gi-lighting", "Templates/StressGiLighting", "Global SDF, DDGI Probe Cascade, moving Mesh SDF occluders, 256 dynamic lights, TSR"),
        ("stress-ui-animation", "Templates/StressUiAnimation", "Skinned 60-joint Skeleton crowd + GPU Deformer + TSR + GPU UI & CJK Text Engine"),
    ];
}

/// <summary>Implements <c>icicle bench</c> for zero-dependency micro and Project stress benchmarks.</summary>
public static class BenchRunner
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly double TicksToMs = 1000.0 / Stopwatch.Frequency;

    public static async Task<int> RunCommandAsync(
        IReadOnlyList<string> args,
        CliIo io,
        CliAppOptions opts,
        CancellationToken ct)
    {
        var bag = Launch.ParseArgs(args, Launch.BenchFlags);
        if (bag.GetBool("list"))
            return await WriteListAsync(io, opts, ct).ConfigureAwait(false);

        var tier = BenchTierExtensions.Parse(bag.GetString("tier"));
        var warmup = ParseOptionalNonNegative("warmup", bag.GetString("warmup"));
        var iterations = ParseOptionalPositive("iterations", bag.GetString("iterations"));
        var frames = ParseOptionalPositive("frames", bag.GetString("frames"));
        var dt = ParseOptionalPositiveDouble("dt", bag.GetString("dt")) ?? (1.0 / 60.0);
        var passTiming = bag.GetBool("pass-timing");
        var gpuSync = bag.GetBool("gpu-sync");
        var outPath = bag.GetString("out");
        var mdPath = bag.GetString("markdown");
        var comparePath = bag.GetString("compare");

        var suiteSelectors = bag.GetList("suite") ?? [];
        var templateSelectors = bag.GetList("templates") ?? [];
        var targetGame = Launch.ProjectDirOf(bag.Positionals);

        if (suiteSelectors.Count == 0 && templateSelectors.Count == 0 && targetGame is null)
        {
            throw Launch.UsageError(
                "Specify a Project/Game path, --suite <name|all>, --templates <slug|all>, or --list.");
        }

        var adapterRaw = bag.GetString("adapter");
        var adapter = adapterRaw?.ToLowerInvariant() switch
        {
            null or "" or "software" => GpuAdapterPreference.Software,
            "hardware" => GpuAdapterPreference.Hardware,
            _ => throw Launch.UsageError($"Invalid --adapter \"{adapterRaw}\": expected software or hardware."),
        };

        var threads = ParseOptionalPositive("threads", bag.GetString("threads"));
        var execRaw = bag.GetString("executor");
        var execMode = execRaw?.ToLowerInvariant() switch
        {
            null or "" or "auto" => threads is > 1 ? ExecutorMode.Parallel : ExecutorMode.Auto,
            "single" => ExecutorMode.Single,
            "parallel" => ExecutorMode.Parallel,
            _ => throw Launch.UsageError($"Invalid --executor \"{execRaw}\": expected auto, single or parallel."),
        };

        var seed = ParseOptionalUInt("seed", bag.GetString("seed")) ?? 0u;
        var modeRaw = bag.GetString("mode");
        var appMode = modeRaw?.ToLowerInvariant() switch
        {
            null or "" or "play" => AppMode.Play,
            "edit" => AppMode.Edit,
            _ => throw Launch.UsageError($"Invalid --mode \"{modeRaw}\": expected edit or play."),
        };

        var results = new List<BenchCaseResult>();
        string? gpuVendor = null;
        string? gpuDevice = null;
        string? gpuTier = null;

        if (suiteSelectors.Count > 0)
        {
            var selected = MicroBenchmarkRegistry.Select(suiteSelectors);
            foreach (var spec in selected)
            {
                ct.ThrowIfCancellationRequested();
                results.Add(spec.Run(tier, warmup, iterations, threads, ct));
            }
        }

        var projectTargets = new List<(string Id, string Path)>();
        if (targetGame is not null)
        {
            var full = Path.GetFullPath(targetGame);
            var id = Path.GetFileName(full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            projectTargets.Add((string.IsNullOrEmpty(id) ? targetGame : id, full));
        }
        if (templateSelectors.Count > 0)
        {
            var repoRoot = opts.RepoRoot ?? Publish.FindRepoRoot()
                ?? throw Launch.UsageError("Cannot locate IcicleEngine repository root for --templates.");
            foreach (var (slug, relDir) in SelectTemplates(templateSelectors))
            {
                var full = Path.Combine(repoRoot, relDir);
                if (!Directory.Exists(full))
                    throw Launch.UsageError($"Stress template \"{slug}\" directory not found at \"{full}\".");
                projectTargets.Add((slug, full));
            }
        }

        var defaultWarmup = tier switch
        {
            BenchTier.Smoke => 2,
            BenchTier.Heavy => 10,
            _ => 15,
        };
        var defaultFrames = tier switch
        {
            BenchTier.Smoke => 6,
            BenchTier.Heavy => 30,
            _ => 45,
        };

        foreach (var (id, path) in projectTargets)
        {
            ct.ThrowIfCancellationRequested();
            var runOpts = new RunOptions
            {
                GamePath = path,
                ScenePath = bag.GetString("scene"),
                AssetsDir = bag.GetString("assets"),
                Mode = appMode,
                Without = bag.GetList("without"),
                Configure = ParseConfigure(bag.GetList("config")),
                ExecutorMode = execMode,
                Threads = threads,
                Seed = seed,
                GpuAdapter = adapter,
                Baked = bag.GetBool("baked") ? true : null,
                Dt = dt,
                ExtraPlugins = opts.RuntimePlugins ?? CliEnginePlugins.Default,
                WrapHost = opts.WrapHost ?? NativeRenderHostAdapter.Wrap,
                Gpu = opts.Gpu,
            };

            var (caseRes, devInfo) = await RunProjectAsync(
                id,
                runOpts,
                tier,
                warmup ?? defaultWarmup,
                frames ?? defaultFrames,
                passTiming,
                gpuSync,
                ct).ConfigureAwait(false);
            results.Add(caseRes);
            if (devInfo is not null && gpuDevice is null)
                (gpuVendor, gpuDevice, gpuTier) = devInfo.Value;
        }

        var report = new BenchReport(
            Format: BenchReport.FormatVersion,
            TimestampUtc: DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture),
            Tier: tier.ToSlug(),
            Adapter: adapter == GpuAdapterPreference.Hardware ? "hardware" : "software",
            Executor: execMode.ToString().ToLowerInvariant(),
            Threads: threads,
            Host: BenchHostInfo.Current(gpuVendor, gpuDevice, gpuTier),
            Cases: results);

        BenchComparison? comparison = null;
        if (!string.IsNullOrEmpty(comparePath))
        {
            var fullCompare = Path.GetFullPath(comparePath);
            if (!File.Exists(fullCompare))
                throw Launch.UsageError($"Baseline report not found: \"{comparePath}\".");
            var baseText = await File.ReadAllTextAsync(fullCompare, Encoding.UTF8, ct).ConfigureAwait(false);
            JsonNode? parsedBase;
            try
            {
                parsedBase = JsonNode.Parse(baseText);
            }
            catch (JsonException ex)
            {
                throw Launch.UsageError($"Baseline report \"{comparePath}\" contains invalid JSON: {ex.Message}");
            }
            var baseNode = parsedBase as JsonObject
                ?? throw Launch.UsageError($"Baseline report \"{comparePath}\" is not a valid JSON object.");
            comparison = BenchCompare.Diff(BenchReport.FromJson(baseNode), report);
        }

        var jsonText = $"{JsonUtil.ToCompactJson(report.ToJson(comparison))}\n";
        if (!string.IsNullOrEmpty(outPath))
        {
            await AtomicFile.WriteWholeAsync(Path.GetFullPath(outPath), Utf8NoBom.GetBytes(jsonText), ct)
                .ConfigureAwait(false);
        }
        if (!string.IsNullOrEmpty(mdPath))
        {
            var mdText = report.ToMarkdown(comparison);
            await AtomicFile.WriteWholeAsync(Path.GetFullPath(mdPath), Utf8NoBom.GetBytes(mdText), ct)
                .ConfigureAwait(false);
        }

        await io.Stdout.WriteAsync(jsonText).ConfigureAwait(false);
        return 0;
    }

    private static async Task<int> WriteListAsync(CliIo io, CliAppOptions opts, CancellationToken ct)
    {
        var suitesArr = new JsonArray();
        foreach (var s in MicroBenchmarkRegistry.All)
        {
            suitesArr.Add((JsonNode)new JsonObject
            {
                ["id"] = s.Id,
                ["category"] = s.Category,
                ["description"] = s.Description,
                ["unit"] = s.Unit,
                ["scales"] = new JsonObject
                {
                    ["smoke"] = s.SmokeScale,
                    ["heavy"] = s.HeavyScale,
                    ["extreme"] = s.ExtremeScale,
                },
            });
        }

        var repoRoot = opts.RepoRoot ?? Publish.FindRepoRoot();
        var templatesArr = new JsonArray();
        foreach (var (slug, relDir, focus) in StressTemplateCatalog.All)
        {
            var present = repoRoot is not null && Directory.Exists(Path.Combine(repoRoot, relDir));
            templatesArr.Add((JsonNode)new JsonObject
            {
                ["slug"] = slug,
                ["directory"] = relDir,
                ["focus"] = focus,
                ["present"] = present,
            });
        }

        var payload = new JsonObject
        {
            ["ok"] = true,
            ["suites"] = suitesArr,
            ["templates"] = templatesArr,
        };
        await io.Stdout.WriteAsync($"{JsonUtil.ToCompactJson(payload)}\n").ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return 0;
    }

    private static IReadOnlyList<(string Slug, string RelDir)> SelectTemplates(IReadOnlyList<string> selectors)
    {
        var picked = new List<(string, string)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in selectors)
        {
            foreach (var token in raw.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (string.Equals(token, "all", StringComparison.OrdinalIgnoreCase))
                {
                    foreach (var t in StressTemplateCatalog.All)
                    {
                        if (seen.Add(t.Slug)) picked.Add((t.Slug, t.Directory));
                    }
                    continue;
                }
                var match = StressTemplateCatalog.All.FirstOrDefault(t =>
                    string.Equals(t.Slug, token, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(Path.GetFileName(t.Directory), token, StringComparison.OrdinalIgnoreCase));
                if (match.Slug is null)
                    throw Launch.UsageError($"Unknown stress template \"{token}\". Run `icicle bench --list` to inspect available slugs.");
                if (seen.Add(match.Slug)) picked.Add((match.Slug, match.Directory));
            }
        }
        return picked;
    }

    private static async Task<(BenchCaseResult Result, (string? Vendor, string? Device, string? Tier)? DeviceInfo)> RunProjectAsync(
        string id,
        RunOptions runOpts,
        BenchTier tier,
        int warmup,
        int frames,
        bool passTiming,
        bool gpuSync,
        CancellationToken ct)
    {
        var (app, rev, _) = await HeadlessRunner.StartHeadlessAppAsync(runOpts, ct).ConfigureAwait(false);
        try
        {
            var client = new ProtocolClient(
                (app.Inspection ?? new InspectionServer(app)).CreateHandler(new InspectionServeOptions(ReadOnly: false)));

            // Apply unified stress.Config tier when the loaded scene exposes a "stress" control entity.
            var appliedTierNote = await TryApplyStressTierAsync(app, client, tier, ct).ConfigureAwait(false);

            var hasRender = HasRenderer(app);
            (string? Vendor, string? Device, string? Tier)? devInfo = null;
            if (hasRender)
            {
                if (passTiming)
                    await TryCallAsync(client, "render.set_pass_timing", new JsonObject { ["enabled"] = true }, ct).ConfigureAwait(false);
                var di = await TryCallAsync(client, "render.device_info", null, ct).ConfigureAwait(false) as JsonObject;
                if (di is not null)
                {
                    var ad = di["adapter"] as JsonObject;
                    devInfo = (
                        ad?["vendor"]?.GetValue<string>(),
                        ad?["device"]?.GetValue<string>() ?? ad?["description"]?.GetValue<string>(),
                        di["tier"]?.GetValue<string>());
                }
            }

            // Settle initial assets & shader pipelines during warmup so measurements capture steady-state execution.
            await app.Assets.SettledAsync().ConfigureAwait(false);
            var totalWarmup = Math.Max(0, warmup);
            for (var w = 0; w < totalWarmup; w++)
            {
                ct.ThrowIfCancellationRequested();
                await app.Assets.SettledAsync().ConfigureAwait(false);
                app.Step(runOpts.Dt);
                if (w == 0 && hasRender)
                    await TryCallAsync(client, "render.ready", null, ct).ConfigureAwait(false);
            }
            if (hasRender)
            {
                await TryCallAsync(client, "render.ready", null, ct).ConfigureAwait(false);
                await DrainGpuQueueAsync(app, throwOnError: false).ConfigureAwait(false);
            }

            var stepCursor = app.Profiles.End;
            var gpuCursor = hasRender ? await ReadGpuCursorAsync(client, ct).ConfigureAwait(false) : 0;

            var g0Before = GC.CollectionCount(0);
            var g1Before = GC.CollectionCount(1);
            var g2Before = GC.CollectionCount(2);
            var allocBefore = GC.GetTotalAllocatedBytes(precise: false);

            var samples = new double[frames];
            for (var f = 0; f < frames; f++)
            {
                ct.ThrowIfCancellationRequested();
                var t0 = Stopwatch.GetTimestamp();
                app.Step(runOpts.Dt);
                if (gpuSync && hasRender)
                    await DrainGpuQueueAsync(app, throwOnError: true).ConfigureAwait(false);
                var t1 = Stopwatch.GetTimestamp();
                samples[f] = (t1 - t0) * TicksToMs;
            }

            var allocDelta = Math.Max(0L, GC.GetTotalAllocatedBytes(precise: false) - allocBefore);
            var mem = new BenchMemoryStats(
                AllocatedBytes: allocDelta,
                Gen0: GC.CollectionCount(0) - g0Before,
                Gen1: GC.CollectionCount(1) - g1Before,
                Gen2: GC.CollectionCount(2) - g2Before,
                WorkingSetBytes: Environment.WorkingSet);

            if (hasRender)
            {
                await DrainGpuQueueAsync(app, throwOnError: gpuSync).ConfigureAwait(false);
                await Task.Yield();
            }

            var stepSummary = SummarizeStepProfiles(app.Profiles.ReadSince(stepCursor).Records);
            var gpuSummary = hasRender ? await ReadGpuSummaryAsync(client, gpuCursor, ct).ConfigureAwait(false) : null;
            var counters = await ReadCountersAsync(client, ct).ConfigureAwait(false);

            var result = new BenchCaseResult(
                Id: id,
                Kind: "project",
                Category: "template",
                Tier: tier.ToSlug(),
                Description: $"End-to-end headless benchmark for {id}",
                Unit: "frames/s",
                ItemsPerSample: 1.0,
                Warmup: totalWarmup,
                Stats: BenchStats.Compute(samples, 1.0),
                Memory: mem,
                StepSummary: stepSummary,
                GpuSummary: gpuSummary,
                Counters: counters,
                Notes: appliedTierNote);

            return (result, devInfo);
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
            rev?.Unload();
        }
    }

    private static bool HasRenderer(App app)
    {
        try
        {
            _ = Renderer.Of(app);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return false;
        }
    }

    private static async Task DrainGpuQueueAsync(App app, bool throwOnError)
    {
        try
        {
            var device = Renderer.Of(app).Session.Device;
            await device.Queue.OnSubmittedWorkDoneAsync().ConfigureAwait(false);
        }
        catch (Exception ex) when (!throwOnError && ex is not OperationCanceledException)
        {
            // Ignore when a headless app has no active GPU session.
        }
    }

    private static async Task<string?> TryApplyStressTierAsync(
        App app,
        ProtocolClient client,
        BenchTier tier,
        CancellationToken ct)
    {
        if (app.World.FindBySceneId("stress") is not Entity entity || entity.IsNone)
            return null;
        if (app.Registry.GetEntry(ComponentDefinition.Kind, "stress.Config") is null)
            return null;

        var res = await TryCallAsync(
            client,
            "world.mutate_components",
            new JsonObject
            {
                ["entity"] = "stress",
                ["components"] = new JsonObject
                {
                    ["stress.Config"] = new JsonObject
                    {
                        ["tier"] = tier.ToTemplateTierIndex(),
                    },
                },
            },
            ct).ConfigureAwait(false);
        return res is not null ? $"tier={tier.ToSlug()}" : null;
    }

    private static async Task<int> ReadGpuCursorAsync(ProtocolClient client, CancellationToken ct)
    {
        var obj = await TryCallAsync(client, "render.gpu_profiles", new JsonObject { ["since"] = 0 }, ct).ConfigureAwait(false) as JsonObject;
        return obj?["cursor"]?.GetValue<int>() ?? 0;
    }

    private static async Task<BenchGpuSummary?> ReadGpuSummaryAsync(ProtocolClient client, int since, CancellationToken ct)
    {
        var obj = await TryCallAsync(client, "render.gpu_profiles", new JsonObject { ["since"] = since }, ct).ConfigureAwait(false) as JsonObject;
        if (obj is null)
            return null;
        var unavailable = obj["gpuUnavailable"]?.GetValue<string>();
        var list = new List<double>();
        var quantized = false;
        var passAgg = new Dictionary<(string Id, string Feature), (double Sum, double Max, int Count)>();

        if (obj["profiles"] is JsonArray arr)
        {
            foreach (var n in arr)
            {
                if (n is not JsonObject po) continue;
                var ms = po["ms"]?.GetValue<double>() ?? 0.0;
                list.Add(ms);
                if (po["quantized"]?.GetValue<bool>() == true) quantized = true;
                if (po["passes"] is JsonArray pa)
                {
                    foreach (var pn in pa)
                    {
                        if (pn is not JsonObject pObj) continue;
                        var pid = pObj["id"]?.GetValue<string>() ?? string.Empty;
                        var feat = pObj["feature"]?.GetValue<string>() ?? string.Empty;
                        var pms = pObj["ms"]?.GetValue<double>() ?? 0.0;
                        var key = (pid, feat);
                        passAgg[key] = passAgg.TryGetValue(key, out var cur)
                            ? (cur.Sum + pms, Math.Max(cur.Max, pms), cur.Count + 1)
                            : (pms, pms, 1);
                    }
                }
            }
        }

        if (list.Count == 0)
            return new BenchGpuSummary(0, 0, 0, 0, false, unavailable ?? "no-samples", []);

        var stats = BenchStats.Compute(CollectionsMarshal.AsSpan(list), 1.0);
        var topPasses = passAgg
            .Select(kv => new BenchGpuPassTiming(kv.Key.Id, kv.Key.Feature, kv.Value.Sum / kv.Value.Count, kv.Value.Max))
            .OrderByDescending(static p => p.MeanMs)
            .Take(8)
            .ToArray();

        return new BenchGpuSummary(list.Count, stats.MeanMs, stats.P50Ms, stats.P95Ms, quantized, unavailable, topPasses);
    }

    private static BenchStepSummary? SummarizeStepProfiles(IReadOnlyList<StepProfileEntry> entries)
    {
        if (entries.Count == 0)
            return null;

        double wallSum = 0.0;
        double critSum = 0.0;
        double concSum = 0.0;
        int concCount = 0;
        var sysAgg = new Dictionary<string, (double Sum, double Max, int Count)>(StringComparer.Ordinal);

        foreach (var e in entries)
        {
            wallSum += e.WallMs;
            double stepCrit = 0.0;
            foreach (var sch in e.Schedules)
            {
                stepCrit += sch.CriticalPathMs;
                if (sch.WorkMs > 0.0)
                {
                    concSum += sch.Concurrency;
                    concCount++;
                }
            }
            critSum += stepCrit;

            var perStep = new Dictionary<string, double>(StringComparer.Ordinal);
            foreach (var sp in e.Spans)
            {
                var dur = Math.Max(0.0, sp.EndMs - sp.StartMs);
                perStep[sp.System] = perStep.TryGetValue(sp.System, out var prev) ? prev + dur : dur;
            }
            foreach (var (sys, dur) in perStep)
            {
                sysAgg[sys] = sysAgg.TryGetValue(sys, out var cur)
                    ? (cur.Sum + dur, Math.Max(cur.Max, dur), cur.Count + 1)
                    : (dur, dur, 1);
            }
        }

        var topSystems = sysAgg
            .Select(kv => new BenchSystemTiming(kv.Key, kv.Value.Sum / kv.Value.Count, kv.Value.Max))
            .OrderByDescending(static s => s.MeanMs)
            .Take(8)
            .ToArray();

        return new BenchStepSummary(
            MeanWallMs: wallSum / entries.Count,
            MeanCriticalPathMs: critSum / entries.Count,
            MeanConcurrency: concCount > 0 ? concSum / concCount : 1.0,
            TopSystems: topSystems);
    }

    private static async Task<IReadOnlyDictionary<string, double>> ReadCountersAsync(ProtocolClient client, CancellationToken ct)
    {
        var dict = new Dictionary<string, double>(StringComparer.Ordinal);
        var obj = await TryCallAsync(client, "perf.read", null, ct).ConfigureAwait(false) as JsonObject;
        if (obj?["counters"] is JsonObject co)
        {
            foreach (var kv in co)
            {
                if (kv.Value is not null)
                    dict[kv.Key] = kv.Value.GetValue<double>();
            }
        }
        return dict;
    }

    private static async Task<JsonNode?> TryCallAsync(
        ProtocolClient client,
        string method,
        JsonObject? parameters,
        CancellationToken ct)
    {
        try
        {
            return await client.CallAsync(method, parameters, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return null;
        }
    }

    private static int? ParseOptionalNonNegative(string name, string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v < 0)
            throw Launch.UsageError($"--{name} must be a non-negative integer.");
        return v;
    }

    private static int? ParseOptionalPositive(string name, string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) || v <= 0)
            throw Launch.UsageError($"--{name} must be a positive integer.");
        return v;
    }

    private static uint? ParseOptionalUInt(string name, string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        if (!uint.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var v))
            throw Launch.UsageError($"--{name} must be a non-negative 32-bit integer.");
        return v;
    }

    private static double? ParseOptionalPositiveDouble(string name, string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return null;
        var slash = raw.IndexOf('/');
        if (slash > 0 &&
            double.TryParse(raw[..slash], NumberStyles.Float, CultureInfo.InvariantCulture, out var num) &&
            double.TryParse(raw[(slash + 1)..], NumberStyles.Float, CultureInfo.InvariantCulture, out var den) &&
            den > 0.0 && num > 0.0 && double.IsFinite(num / den))
        {
            return num / den;
        }
        if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) || v <= 0.0 || !double.IsFinite(v))
            throw Launch.UsageError($"--{name} must be a positive number or fraction.");
        return v;
    }

    private static IReadOnlyDictionary<string, JsonObject>? ParseConfigure(IReadOnlyList<string>? items)
    {
        if (items is not { Count: > 0 }) return null;
        var map = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            var eq = item.IndexOf('=');
            if (eq <= 0)
                throw Launch.UsageError($"Invalid --config \"{item}\": expected <plugin>=<JSON object>.");
            var plugin = item[..eq].Trim();
            JsonNode? parsedNode;
            try
            {
                parsedNode = JsonNode.Parse(item[(eq + 1)..]);
            }
            catch (JsonException ex)
            {
                throw Launch.UsageError($"Invalid --config \"{item}\": {ex.Message}");
            }
            var parsed = parsedNode as JsonObject
                ?? throw Launch.UsageError($"Invalid --config \"{item}\": value must be a JSON object.");
            map[plugin] = parsed;
        }
        return map;
    }
}
