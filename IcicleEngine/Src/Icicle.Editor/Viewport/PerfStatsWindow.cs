using System.Collections.Immutable;
using System.Text.Json.Nodes;

namespace Icicle.Editor.Viewport;

/// <summary>One timed item (Schedule, System or GPU pass): per-step average, worst step, and calls per step.</summary>
public sealed record PerfTiming(string Name, string Group, double AvgMs, double MaxMs, double Calls);

/// <summary>Timings over the trailing window, every list sorted slowest first.</summary>
public sealed record PerfTimings(
    int Steps,
    double CpuAvgMs,
    double CpuMaxMs,
    ImmutableArray<PerfTiming> Schedules,
    ImmutableArray<PerfTiming> Systems,
    int GpuFrames,
    double GpuAvgMs,
    ImmutableArray<PerfTiming> GpuPasses);

/// <summary>
/// Keeps the CPU Step Profiles of the trailing second (by Step start time) and the last 60 GPU Frame Profiles,
/// as read from <c>perf.profiles</c> and <c>render.gpu_profiles</c>.
/// </summary>
public sealed class PerfStatsWindow
{
    public const double WindowMs = 1000.0;
    public const int GpuFrameLimit = 60;

    private readonly record struct Item(string Name, string Group, double Ms, int Calls);
    private readonly record struct Sample(double StartMs, double Ms, Item[] Items, Item[] Groups);

    private readonly List<Sample> _cpu = [];
    private readonly List<Sample> _gpu = [];

    public void Clear()
    {
        _cpu.Clear();
        _gpu.Clear();
    }

    /// <summary>Adds <c>perf.profiles</c> records (read with <c>spans: true</c>).</summary>
    public void AddCpu(JsonArray profiles)
    {
        foreach (var node in profiles)
        {
            if (node is not JsonObject rec ||
                !JsonNodeHelpers.TryGetDouble(rec["startMs"], out var start) ||
                !JsonNodeHelpers.TryGetDouble(rec["wallMs"], out var wall))
            {
                continue;
            }
            var systems = new Dictionary<(string, string), Item>();
            if (rec["spans"] is JsonArray spans)
            {
                foreach (var s in spans)
                {
                    if (s is not JsonObject span ||
                        !JsonNodeHelpers.TryGetString(span["system"], out var system) ||
                        !JsonNodeHelpers.TryGetDouble(span["startMs"], out var from) ||
                        !JsonNodeHelpers.TryGetDouble(span["endMs"], out var to))
                    {
                        continue;
                    }
                    var schedule = JsonNodeHelpers.TryGetString(span["schedule"], out var sc) ? sc : string.Empty;
                    systems.TryGetValue((schedule, system), out var prev);
                    systems[(schedule, system)] = new Item(system, schedule, prev.Ms + (to - from), prev.Calls + 1);
                }
            }
            var schedules = new Dictionary<string, Item>(StringComparer.Ordinal);
            if (rec["schedules"] is JsonArray list)
            {
                foreach (var s in list)
                {
                    if (s is not JsonObject sp ||
                        !JsonNodeHelpers.TryGetString(sp["schedule"], out var name) ||
                        !JsonNodeHelpers.TryGetDouble(sp["wallMs"], out var ms))
                    {
                        continue;
                    }
                    schedules.TryGetValue(name, out var prev);
                    schedules[name] = new Item(name, string.Empty, prev.Ms + ms, prev.Calls + 1);
                }
            }
            _cpu.Add(new Sample(start, wall, [.. systems.Values], [.. schedules.Values]));
        }
        if (_cpu.Count == 0) return;
        var newest = _cpu.Max(static s => s.StartMs);
        _cpu.RemoveAll(s => newest - s.StartMs >= WindowMs);
    }

    /// <summary>Adds <c>render.gpu_profiles</c> records; passes are present only while pass timing is on.</summary>
    public void AddGpu(JsonArray profiles)
    {
        foreach (var node in profiles)
        {
            if (node is not JsonObject rec || !JsonNodeHelpers.TryGetDouble(rec["ms"], out var ms)) continue;
            var passes = new Dictionary<string, Item>(StringComparer.Ordinal);
            if (rec["passes"] is JsonArray list)
            {
                foreach (var p in list)
                {
                    if (p is not JsonObject pass ||
                        !JsonNodeHelpers.TryGetString(pass["id"], out var id) ||
                        !JsonNodeHelpers.TryGetDouble(pass["ms"], out var passMs))
                    {
                        continue;
                    }
                    var view = JsonNodeHelpers.TryGetString(pass["view"], out var v) ? v : string.Empty;
                    passes.TryGetValue(id, out var prev);
                    passes[id] = new Item(id, view, prev.Ms + passMs, prev.Calls + 1);
                }
            }
            _gpu.Add(new Sample(0, ms, [.. passes.Values], []));
        }
        if (_gpu.Count > GpuFrameLimit) _gpu.RemoveRange(0, _gpu.Count - GpuFrameLimit);
    }

    public PerfTimings Read() => new(
        _cpu.Count,
        Average(_cpu),
        _cpu.Count == 0 ? 0 : _cpu.Max(static s => s.Ms),
        Fold(_cpu, static s => s.Groups, perStep: true),
        Fold(_cpu, static s => s.Items, perStep: true),
        _gpu.Count,
        Average(_gpu),
        Fold(_gpu, static s => s.Items, perStep: false));

    private static double Average(List<Sample> samples) => samples.Count == 0 ? 0 : samples.Average(static s => s.Ms);

    // perStep averages over every sample, counting the ones an item is missing from as 0 ms (a System's cost per Step);
    // otherwise over the samples the item appears in (a GPU pass, timed only on some frames).
    private static ImmutableArray<PerfTiming> Fold(List<Sample> samples, Func<Sample, Item[]> items, bool perStep)
    {
        var totals = new Dictionary<(string, string), (double Sum, double Max, int Calls, int Seen)>();
        foreach (var sample in samples)
        {
            foreach (var item in items(sample))
            {
                totals.TryGetValue((item.Group, item.Name), out var t);
                totals[(item.Group, item.Name)] = (t.Sum + item.Ms, Math.Max(t.Max, item.Ms), t.Calls + item.Calls, t.Seen + 1);
            }
        }
        return [.. totals
            .Select(kv =>
            {
                var n = perStep ? Math.Max(1, samples.Count) : kv.Value.Seen;
                return new PerfTiming(kv.Key.Item2, kv.Key.Item1, kv.Value.Sum / n, kv.Value.Max, (double)kv.Value.Calls / n);
            })
            .OrderByDescending(static t => t.AvgMs)
            .ThenBy(static t => t.Name, StringComparer.Ordinal)];
    }
}
