using System.Text.Json.Nodes;

namespace Icicle.Editor;

/// <summary>
/// One read of an App's profiles: its new Step Profiles (<c>perf.profiles</c>, with System spans when
/// <paramref name="Spans"/>) and, when they were read, its new GPU Frame Profiles (<c>render.gpu_profiles</c>).
/// A list is <see langword="null"/> when it was not read, its read failed, or the read only set its cursor.
/// </summary>
public sealed record ProfileBatch(JsonArray? Cpu, bool Spans, JsonArray? Gpu, bool GpuUnsupported);

/// <summary>
/// One App's Step Profiles and GPU Frame Profiles, read with one cursor each for all its readers: while any joined
/// reader ticks it, it reads at most every <see cref="AppSession.StatsMs"/> and hands each batch to every reader. A read
/// asks for System spans, or for GPU Frame Profiles, when a reader asked for them since the last read.
/// It never back-fills: the first reader to join after none, a replaced App, and a read that skipped GPU Frame Profiles
/// drop the cursor, and a read without a cursor only moves it to the end, so readers get only what is read from then on.
/// GPU Frame Profiles land after their Step Profiles, so from a read that started the GPU list afresh on, those of Steps
/// before the first Step Profile handed out since then reach no reader either.
/// </summary>
public sealed class ProfileFeed
{
    /// <summary>Most profiles of each kind one read returns: all the App keeps, so a read without a cursor reaches the end.</summary>
    public const int Limit = 300;

    private readonly AppSession _app;
    private readonly AppPoll _poll;
    private readonly List<Action<ProfileBatch>> _readers = [];
    private int _joined;
    private long? _cpuSince;
    private long? _gpuSince;
    private long? _gpuFromStep;
    private bool _spans;
    private bool _gpu;

    internal ProfileFeed(AppSession app)
    {
        _app = app;
        _poll = app.Poll("profiles.poll", AppSession.StatsMs, ReadAsync, Apply);
        app.OnReplaced(DropCursors);
    }

    /// <summary>Hands every batch read from now on to <paramref name="reader"/>.</summary>
    public void OnRead(Action<ProfileBatch> reader)
    {
        ArgumentNullException.ThrowIfNull(reader);
        _readers.Add(reader);
    }

    /// <summary>A reader starts reading. The first after none starts afresh: nothing made before reaches any reader.</summary>
    public void Join()
    {
        if (_joined++ > 0) return;
        _poll.Forget();
        DropCursors();
    }

    /// <summary>A reader stops reading. What the App makes while no reader is joined reaches no reader.</summary>
    public void Leave()
    {
        if (_joined == 0) throw new InvalidOperationException("ProfileFeed.Leave without a matching Join.");
        _joined--;
    }

    /// <summary>Once per frame for each joined reader while what it feeds is shown.</summary>
    public void Tick(double now, bool spans, bool gpu)
    {
        if (_joined == 0) throw new InvalidOperationException("ProfileFeed.Tick without a joined reader.");
        _spans |= spans;
        _gpu |= gpu;
        _poll.Tick(now);
    }

    private void DropCursors()
    {
        _cpuSince = null;
        _gpuSince = null;
    }

    private sealed record Answer(bool Spans, JsonObject? Cpu, bool CpuFirst, JsonObject? Gpu, bool GpuFirst);

    private async Task<Answer> ReadAsync()
    {
        var spans = _spans;
        var gpu = _gpu;
        _spans = false;
        _gpu = false;
        // GPU frames made while no read asked for them must not arrive with a later one.
        if (!gpu) _gpuSince = null;
        var cpuFirst = _cpuSince is null;
        var gpuFirst = gpu && _gpuSince is null;
        var cpuParams = new JsonObject { ["limit"] = Limit, ["spans"] = spans && !cpuFirst };
        if (_cpuSince is { } cpuSince) cpuParams["since"] = cpuSince;
        var cpuTask = TryCallAsync("perf.profiles", cpuParams);
        var gpuTask = Task.FromResult<JsonObject?>(null);
        if (gpu)
        {
            var gpuParams = new JsonObject { ["limit"] = Limit };
            if (_gpuSince is { } gpuSince) gpuParams["since"] = gpuSince;
            gpuTask = TryCallAsync("render.gpu_profiles", gpuParams);
        }
        await Task.WhenAll(cpuTask, gpuTask);
        return new Answer(spans, cpuTask.Result, cpuFirst, gpuTask.Result, gpuFirst);
    }

    private void Apply(Answer answer)
    {
        if (JsonNodeHelpers.TryGetInt64(answer.Cpu?["cursor"], out var cpuCursor)) _cpuSince = cpuCursor;
        if (JsonNodeHelpers.TryGetInt64(answer.Gpu?["cursor"], out var gpuCursor)) _gpuSince = gpuCursor;
        // A list read without a cursor only sets it: what it returned was made before any reader read it.
        var cpu = answer.CpuFirst ? null : answer.Cpu?["profiles"] as JsonArray;
        var gpu = answer.GpuFirst ? null : answer.Gpu;
        var gpuList = gpu is null ? null : gpu["profiles"] as JsonArray ?? [];
        // GPU Frame Profiles land after their Step Profiles: keep only those of Steps from the first Step Profile
        // handed out since the GPU list started afresh.
        if (answer.GpuFirst) _gpuFromStep = null;
        if (_gpuFromStep is null && cpu is [var first, ..] && JsonNodeHelpers.TryGetInt64(first?["step"], out var firstStep))
            _gpuFromStep = firstStep;
        gpuList?.RemoveAll(p =>
            _gpuFromStep is not { } from || !JsonNodeHelpers.TryGetInt64(p?["step"], out var step) || step < from);
        var batch = new ProfileBatch(
            cpu,
            answer.Spans,
            gpuList,
            JsonNodeHelpers.TryGetString(gpu?["gpuUnavailable"], out var why) && why == "unsupported");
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
