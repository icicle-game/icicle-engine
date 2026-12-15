using System.Text.Json.Nodes;

namespace Icicle.Editor;

/// <summary>
/// One read of an App's profiles: its new Step Profiles (<c>perf.profiles</c>, with System spans when
/// <paramref name="Spans"/>) and, when they were read, its new GPU Frame Profiles (<c>render.gpu_profiles</c>).
/// A list is <see langword="null"/> when it was not read or its read failed.
/// </summary>
public sealed record ProfileBatch(JsonArray? Cpu, bool Spans, JsonArray? Gpu, bool GpuUnsupported);

/// <summary>
/// One App's Step Profiles and GPU Frame Profiles, read with one cursor each for all its readers: while any reader
/// ticks it, it reads at most every <see cref="AppSession.StatsMs"/> and hands each batch to every reader. A read asks
/// for System spans, or for GPU Frame Profiles, when a reader asked for them since the last read.
/// </summary>
public sealed class ProfileFeed
{
    /// <summary>Most Step Profiles one read returns: all the App keeps.</summary>
    public const int CpuLimit = 300;

    /// <summary>Most GPU Frame Profiles one read returns.</summary>
    public const int GpuLimit = 120;

    private readonly AppSession _app;
    private readonly AppPoll _poll;
    private readonly List<Action<ProfileBatch>> _readers = [];
    private long? _cpuSince;
    private long? _gpuSince;
    private bool _spans;
    private bool _gpu;

    internal ProfileFeed(AppSession app)
    {
        _app = app;
        _poll = app.Poll("profiles.poll", AppSession.StatsMs, ReadAsync, Apply);
        app.OnReplaced(() =>
        {
            _cpuSince = null;
            _gpuSince = null;
        });
    }

    /// <summary>Hands every batch read from now on to <paramref name="reader"/>.</summary>
    public void OnRead(Action<ProfileBatch> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        _readers.Add(reader);
    }

    /// <summary>Once per frame for each reader while what it feeds is shown.</summary>
    public void Tick(double now, bool spans, bool gpu)
    {
        _spans |= spans;
        _gpu |= gpu;
        _poll.Tick(now);
    }

    private sealed record Answer(bool Spans, JsonObject? Cpu, JsonObject? Gpu);

    private async Task<Answer> ReadAsync()
    {
        var spans = _spans;
        var gpu = _gpu;
        _spans = false;
        _gpu = false;
        var cpuParams = new JsonObject { ["limit"] = CpuLimit, ["spans"] = spans };
        if (_cpuSince is { } cpuSince) cpuParams["since"] = cpuSince;
        var cpuTask = TryCallAsync("perf.profiles", cpuParams);
        var gpuTask = Task.FromResult<JsonObject?>(null);
        if (gpu)
        {
            var gpuParams = new JsonObject { ["limit"] = GpuLimit };
            if (_gpuSince is { } gpuSince) gpuParams["since"] = gpuSince;
            gpuTask = TryCallAsync("render.gpu_profiles", gpuParams);
        }
        await Task.WhenAll(cpuTask, gpuTask);
        return new Answer(spans, cpuTask.Result, gpuTask.Result);
    }

    private void Apply(Answer answer)
    {
        if (JsonNodeHelpers.TryGetInt64(answer.Cpu?["cursor"], out var cpuCursor)) _cpuSince = cpuCursor;
        if (JsonNodeHelpers.TryGetInt64(answer.Gpu?["cursor"], out var gpuCursor)) _gpuSince = gpuCursor;
        var batch = new ProfileBatch(
            answer.Cpu?["profiles"] as JsonArray,
            answer.Spans,
            answer.Gpu is null ? null : answer.Gpu["profiles"] as JsonArray ?? [],
            JsonNodeHelpers.TryGetString(answer.Gpu?["gpuUnavailable"], out var why) && why == "unsupported");
        foreach (var reader in _readers) reader(batch);
    }

    // One failing method must not blank what the other one read.
    private async Task<JsonObject?> TryCallAsync(string method, JsonObject parameters)
    {
        try { return await _app.CallAsync(method, parameters) as JsonObject; }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected($"profiles:{method}", ex);
            return null;
        }
    }
}
