using System.Collections.Frozen;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Icicle.Editor;

public sealed record JobProgress(int Done, int Total);
public sealed record GpuStatusInfo(string Name, string Tier, bool Software);
public sealed record ActiveUpscalerInfo(string Backend, double RenderScale);
public sealed record WindowUpscalingInfo(bool Enabled, string Backend, string Quality, double? RenderScale = null);

/// <summary>Snapshot of status bar metrics for one hosted App.</summary>
public interface IStatusFeedSnapshot
{
    int Errors { get; }
    int Warnings { get; }
    string? Problem { get; }
    JobProgress? Jobs { get; }
    double? Fps { get; }
    GpuStatusInfo? Gpu { get; }
    ActiveUpscalerInfo? Upscaler { get; }
    WindowUpscalingInfo? Upscaling { get; }
    string? MissingUpscaler { get; }
}

/// <summary>Polls log error/warning counts, asset job progress, FPS, GPU adapter info, and upscaling over JSON-RPC.</summary>
public sealed partial class StatusFeed : IStatusFeedSnapshot
{
    private static readonly FrozenDictionary<string, string> VendorSpellings =
        new[] { "NVIDIA", "GeForce", "RTX", "GTX", "AMD", "RX", "XT", "XTX", "UHD", "HD", "ATI", "Xe" }
            .ToFrozenDictionary(static w => w.ToLowerInvariant(), static w => w, StringComparer.Ordinal);

    [GeneratedRegex(@"^(r|tm|\(r\)|\(tm\))$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TrademarkRegex();

    [GeneratedRegex(@"[\s-]+", RegexOptions.CultureInvariant)]
    private static partial Regex WordSplitRegex();

    private readonly AppSession _app;
    private readonly Action? _onChange;
    private readonly AppPoll _poll;
    private long _cursor;

    public int Errors { get; private set; }
    public int Warnings { get; private set; }
    public string? Problem { get; private set; }
    public JobProgress? Jobs { get; private set; }
    public double? Fps { get; private set; }
    public GpuStatusInfo? Gpu { get; private set; }
    public ActiveUpscalerInfo? Upscaler { get; private set; }
    public WindowUpscalingInfo? Upscaling { get; private set; }
    public string? MissingUpscaler { get; private set; }

    public StatusFeed(AppSession app, Action? onChange = null)
    {
        _app = app ?? throw new ArgumentNullException(nameof(app));
        _onChange = onChange;
        _poll = app.Poll("status_feed.poll", AppSession.StatsMs, ReadAsync, Apply);
        _app.OnReplaced(() =>
        {
            _cursor = 0;
            Errors = 0;
            Warnings = 0;
            Problem = null;
        });
    }

    /// <summary>Once per frame: reads the metrics at most every <see cref="AppSession.StatsMs"/>.</summary>
    public void Frame(double now) => _poll.Tick(now);

    /// <summary>Joins the read in flight, or reads the metrics now.</summary>
    public Task PullAsync() => _poll.PullAsync();

    /// <summary>Formats a GPU adapter description/device slug into a short human-readable product name.</summary>
    public static string FormatAdapterName(string? description, string? device, string? vendor, bool fallback)
    {
        var desc = description ?? string.Empty;
        var colon = desc.IndexOf(':', StringComparison.Ordinal);
        var driver = (colon < 0 ? desc : desc[..colon]).Trim();
        if (fallback || string.IsNullOrEmpty(device))
            return driver.Length > 0 ? driver : (vendor ?? string.Empty);

        var words = new List<string>();
        foreach (var raw in WordSplitRegex().Split(device))
        {
            if (raw.Length == 0 || TrademarkRegex().IsMatch(raw)) continue;
            if (string.Equals(raw, "graphics", StringComparison.OrdinalIgnoreCase)) break;
            if (VendorSpellings.TryGetValue(raw.ToLowerInvariant(), out var canonical))
                words.Add(canonical);
            else if (raw.Any(char.IsAsciiDigit))
                words.Add(raw.ToUpperInvariant());
            else
                words.Add(char.ToUpperInvariant(raw[0]) + raw[1..]);
        }
        return string.Join(' ', words);
    }

    private sealed record Metrics(JsonNode? Log, JsonNode? Jobs, JsonNode? Frame, JsonNode? Views, JsonNode? Device);

    private async Task<Metrics> ReadAsync()
    {
        var logTask = _app.CallAsync("log.read", new JsonObject { ["since"] = _cursor, ["level"] = "warn" });
        var jobsTask = TryCallAsync(() => _app.CallAsync("asset.jobs"));
        var frameTask = TryCallAsync(() => _app.CallAsync("render.frame_stats"));
        var viewsTask = TryCallAsync(() => _app.CallAsync("render.view_info"));
        var deviceTask = TryCallAsync(() => _app.OnceAsync("render.device_info"));
        await Task.WhenAll(logTask, jobsTask, frameTask, viewsTask, deviceTask);
        return new Metrics(logTask.Result, jobsTask.Result, frameTask.Result, viewsTask.Result, deviceTask.Result);
    }

    private void Apply(Metrics read)
    {
        var before = SnapshotSignature();
        if (read.Log is JsonObject logObj)
        {
            if (JsonNodeHelpers.TryGetInt64(logObj["cursor"], out var cur)) _cursor = cur;
            if (logObj["records"] is JsonArray recs)
            {
                foreach (var item in recs)
                {
                    if (item is not JsonObject ro) continue;
                    var level = JsonNodeHelpers.TryGetString(ro["level"], out var lv) ? lv : "warn";
                    if (level == "error") Errors++;
                    else Warnings++;
                    if (JsonNodeHelpers.TryGetString(ro["msg"], out var msg) ||
                        JsonNodeHelpers.TryGetString(ro["message"], out msg))
                    {
                        Problem = msg;
                    }
                }
            }
        }

        if (read.Jobs is JsonObject jobsObj)
        {
            var importing = JsonNodeHelpers.TryGetInt64(jobsObj["importing"], out var imp) ? (int)imp : 0;
            var baking = JsonNodeHelpers.TryGetInt64(jobsObj["baking"], out var bak) ? (int)bak : 0;
            var done = JsonNodeHelpers.TryGetInt64(jobsObj["done"], out var dn) ? (int)dn : 0;
            var running = importing + baking;
            Jobs = running > 0 ? new JobProgress(done, done + running) : null;
        }
        else
        {
            Jobs = null;
        }

        var frameObj = read.Frame as JsonObject;
        Fps = frameObj is not null && JsonNodeHelpers.TryGetDouble(frameObj["completedFps"], out var fps) ? fps : null;

        if (read.Device is JsonObject devObj && devObj["adapter"] is JsonObject adapter)
        {
            var fallback = JsonNodeHelpers.TryGetBool(adapter["fallback"], out var fb) && fb;
            var desc = JsonNodeHelpers.TryGetString(adapter["description"], out var d) ? d : null;
            var dev = JsonNodeHelpers.TryGetString(adapter["device"], out var dv) ? dv : null;
            var vendor = JsonNodeHelpers.TryGetString(adapter["vendor"], out var vn) ? vn : null;
            var tier = frameObj is not null && JsonNodeHelpers.TryGetString(frameObj["tier"], out var ft)
                ? ft
                : JsonNodeHelpers.TryGetString(devObj["tier"], out var dt) ? dt : string.Empty;
            Gpu = new GpuStatusInfo(FormatAdapterName(desc, dev, vendor, fallback), tier, fallback);
        }
        else
        {
            Gpu = null;
        }

        JsonObject? mainView = null;
        JsonObject? mainWin = null;
        if (read.Views is JsonObject viewsObj)
        {
            if (viewsObj["views"] is JsonArray viewsArr)
            {
                foreach (var v in viewsArr)
                {
                    if (v is JsonObject vo && JsonNodeHelpers.TryGetString(vo["window"], out var wn) && wn == "main")
                    {
                        mainView = vo;
                        break;
                    }
                }
            }
            if (viewsObj["windows"] is JsonArray winsArr)
            {
                foreach (var w in winsArr)
                {
                    if (w is JsonObject wo && JsonNodeHelpers.TryGetString(wo["id"], out var wi) && wi == "main")
                    {
                        mainWin = wo;
                        break;
                    }
                }
            }
        }

        if (mainView?["upscaler"] is JsonObject upObj &&
            JsonNodeHelpers.TryGetString(upObj["backend"], out var upBackend))
        {
            var scale = JsonNodeHelpers.TryGetDouble(upObj["renderScale"], out var rs) ? rs : 1.0;
            Upscaler = new ActiveUpscalerInfo(upBackend, scale);
        }
        else
        {
            Upscaler = null;
        }

        if (mainWin?["upscaling"] is JsonObject wuObj)
        {
            var enabled = JsonNodeHelpers.TryGetBool(wuObj["enabled"], out var en) && en;
            var backend = JsonNodeHelpers.TryGetString(wuObj["backend"], out var wb) ? wb : "auto";
            var quality = JsonNodeHelpers.TryGetString(wuObj["quality"], out var wq) ? wq : "quality";
            double? scale = JsonNodeHelpers.TryGetDouble(wuObj["renderScale"], out var wrs) ? wrs : null;
            Upscaling = new WindowUpscalingInfo(enabled, backend, quality, scale);
        }
        else
        {
            Upscaling = null;
        }

        MissingUpscaler = mainView is not null && Upscaling is { Enabled: true } && (Upscaler?.Backend ?? "none") == "none"
            ? Upscaling.Backend
            : null;

        if (!string.Equals(SnapshotSignature(), before, StringComparison.Ordinal))
            _onChange?.Invoke();
    }

    private string SnapshotSignature() =>
        string.Create(CultureInfo.InvariantCulture,
            $"{Errors}|{Warnings}|{Problem}|{Jobs}|{Fps}|{Gpu}|{Upscaler}|{Upscaling}|{MissingUpscaler}");

    private static async Task<JsonNode?> TryCallAsync(Func<Task<JsonNode?>> call)
    {
        try { return await call(); }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected("status_feed.poll", ex);
            return null;
        }
    }
}
