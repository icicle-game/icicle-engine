using System.Text.Json.Nodes;
using Icicle.Editor.I18n;
using Icicle.UI.Tokens;

namespace Icicle.Editor.Viewport;

/// <summary>Display request for one frame-stats screen-message update.</summary>
public readonly record struct FrameStatsView(string Window, bool Short, MessageCatalog Messages);

/// <summary>
/// Polls FPS, average CPU step duration, and GPU frame duration at most four times a second
/// and prints them via <c>screen.print</c> into a single App window.
/// </summary>
public sealed class FrameStatsOverlay
{
    public const double CompassSize = 64.0;
    public const double ChromeInset = 8.0;
    private const double IdleFps = 10.0;

    private readonly record struct StatsSyncState(bool Clear, string Key, string? Text, string? Window);

    private readonly AppSession _app;
    private readonly string _key;
    private readonly string _syncName;

    private double _lastPoll = double.NegativeInfinity;
    private bool _reading;
    private int _turn;
    private long? _since;
    private double? _cpuMs;

    public FrameStatsOverlay(AppSession app, string key)
    {
        _app = app ?? throw new ArgumentNullException(nameof(app));
        ArgumentException.ThrowIfNullOrEmpty(key);
        _key = key;
        _syncName = $"stats:{key}";
        _app.OnReplaced(() =>
        {
            Stop();
            _since = null;
            _cpuMs = null;
        });
    }

    /// <summary>Builds <c>render.set_screen_layout</c> parameters inset clear of viewport toolbars and compass.</summary>
    public static JsonObject ScreenLayout(DesignTokens tokens, double scale, string window, double bottom = 0.0)
    {
        ArgumentNullException.ThrowIfNull(tokens);
        var top = ChromeInset + tokens.Size.Toolbar + ChromeInset;
        var inset = new JsonObject { ["top"] = top };
        if (bottom > 0.0) inset["bottom"] = bottom + 2.0 * ChromeInset;
        return new JsonObject
        {
            ["window"] = window,
            ["scale"] = scale,
            ["inset"] = inset,
        };
    }

    public void Frame(double now, FrameStatsView view)
    {
        if (_reading || now - _lastPoll < AppSession.StatsMs) return;
        _lastPoll = now;
        _reading = true;
        var mine = _turn;
        EditorAsync.Track(PollAsync(mine, view), "frame_stats.poll");
    }

    public void Hide()
    {
        Stop();
        if (_app.IsSynced(_syncName))
        {
            var clearState = new StatsSyncState(true, _key, null, null);
            _app.Sync(_syncName, "screen.clear", in clearState, static s => new JsonObject { ["key"] = s.Key });
        }
    }

    private void Stop()
    {
        _turn++;
        _lastPoll = double.NegativeInfinity;
    }

    private async Task PollAsync(int mine, FrameStatsView view)
    {
        try
        {
            var statsTask = TryCallAsync("render.frame_stats", null);
            var perfParams = new JsonObject { ["limit"] = 120 };
            if (_since.HasValue) perfParams["since"] = _since.Value;
            var perfTask = TryCallAsync("perf.profiles", perfParams);
            var infoTask = TryCallAsync("app.info", null);
            await Task.WhenAll(statsTask, perfTask, infoTask);

            if (perfTask.Result is JsonObject perfObj)
            {
                if (perfObj["profiles"] is JsonArray arr && arr.Count > 0)
                {
                    var sum = 0.0;
                    var count = 0;
                    foreach (var item in arr)
                    {
                        if (item is JsonObject po && JsonNodeHelpers.TryGetDouble(po["wallMs"], out var w))
                        {
                            sum += w;
                            count++;
                        }
                    }
                    if (count > 0) _cpuMs = sum / count;
                }
                if (JsonNodeHelpers.TryGetInt64(perfObj["cursor"], out var c))
                    _since = c;
            }

            if (mine != _turn || statsTask.Result is not JsonObject read ||
                !JsonNodeHelpers.TryGetDouble(read["completedFps"], out var fps))
            {
                return;
            }

            var paused = infoTask.Result is JsonObject infoObj &&
                         JsonNodeHelpers.TryGetBool(infoObj["paused"], out var p) && p;
            var msg = view.Messages;
            string text;
            if (fps <= 0.0 || (paused && fps <= IdleFps))
            {
                text = msg.Get(I18nKeys.ViewportStatsIdle);
            }
            else
            {
                var lines = new List<string>(3)
                {
                    msg.Format(I18nKeys.ViewportStatsFrame, "fps", fps, "ms", 1000.0 / fps),
                };
                if (_cpuMs.HasValue && !view.Short)
                    lines.Add(msg.Format(I18nKeys.ViewportStatsCpu, _cpuMs.Value));
                if (!view.Short && JsonNodeHelpers.TryGetDouble(read["gpuFrameMs"], out var gpuMs))
                    lines.Add(msg.Format(I18nKeys.ViewportStatsGpu, gpuMs));
                text = string.Join('\n', lines);
            }

            var printState = new StatsSyncState(false, _key, text, view.Window);
            _app.Sync(_syncName, "screen.print", in printState, static s => new JsonObject
            {
                ["key"] = s.Key,
                ["text"] = s.Text,
                ["duration"] = null,
                ["window"] = s.Window,
            });
        }
        finally
        {
            _reading = false;
        }
    }

    private async Task<JsonNode?> TryCallAsync(string method, JsonObject? parameters)
    {
        try { return await _app.CallAsync(method, parameters); }
        catch (Exception ex)
        {
            EditorAsync.ReportIfUnexpected($"frame_stats:{method}", ex);
            return null;
        }
    }
}
