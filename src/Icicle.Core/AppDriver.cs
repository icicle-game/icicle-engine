using System.Runtime.CompilerServices;

namespace Icicle.Core;

/// <summary>Backpressure gate polled only by the real-time <see cref="AppDriver"/>.</summary>
public interface IFramePacing
{
    bool Ready();
}

/// <summary>Requests a single coalesced <see cref="App.Redraw"/> on the next frame while paused.</summary>
public interface IRedrawRequest
{
    void Request();
}

public sealed record DriveOptions(
    bool Paused = false,
    double? FixedDt = null,
    Action<bool, string?>? OnPausedChange = null);

/// <summary>
/// Frame-loop driver supporting real-time stepping (capped at <see cref="MaxStep"/> = 0.1s) with
/// <see cref="IFramePacing"/> backpressure, fixed-dt stepping (bypassing backpressure), Edit Mode
/// zero-dt stepping, auto-pause on exception, and coalesced <see cref="IRedrawRequest"/> redraws.
/// </summary>
public sealed class AppDriver : IRedrawRequest
{
    public const double MaxStep = 0.1;

    private static readonly ConditionalWeakTable<App, AppDriver> ActiveDrivers = new();

    private readonly App _app;
    private Action<Action<double>>? _requestFrame;
    private readonly double? _fixedDt;
    private readonly Action<bool, string?>? _onPausedChange;
    private bool _paused;
    private double? _lastTimestampMs;
    private long _runId;
    private long? _redrawRunId;

    private AppDriver(App app, Action<Action<double>> requestFrame, DriveOptions options)
    {
        _app = app;
        _requestFrame = requestFrame;
        _fixedDt = options.FixedDt;
        _onPausedChange = options.OnPausedChange;
        _paused = options.Paused;
    }

    public bool Paused => _paused;

    public static bool? GetPaused(App app) =>
        ActiveDrivers.TryGetValue(app, out var drv) ? drv._paused : null;

    internal static AppDriver? TryGet(App app) =>
        ActiveDrivers.TryGetValue(app, out var drv) ? drv : null;

    public static AppDriver Start(
        App app,
        Action<Action<double>> requestFrame,
        DriveOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(app);
        ArgumentNullException.ThrowIfNull(requestFrame);
        if (ActiveDrivers.TryGetValue(app, out var existing))
        {
            existing.Stop();
            ActiveDrivers.Remove(app);
        }
        var driver = new AppDriver(app, requestFrame, options ?? new DriveOptions());
        ActiveDrivers.Add(app, driver);
        app.World.InsertObjectResource<IRedrawRequest>(CoreResources.RedrawRequest, driver);
        if (!driver._paused) driver.ScheduleLoop();
        return driver;
    }

    private void SetPaused(bool paused, string? reason = null)
    {
        if (_paused == paused) return;
        _paused = paused;
        _onPausedChange?.Invoke(paused, reason);
    }

    public void Pause() => SetPaused(true);

    public void Resume()
    {
        if (!_paused) return;
        SetPaused(false);
        _lastTimestampMs = null;
        ScheduleLoop();
    }

    public void ManualStep(int frames = 1, double dt = 1.0 / 60.0)
    {
        if (!_paused)
        {
            throw new IcicleError(
                IcicleErrorCodes.BadState,
                "The App is running; only a paused App steps by hand.",
                hint: "Call Pause first.");
        }
        for (var i = 0; i < frames; i++) _app.Step(dt);
    }

    public void Stop()
    {
        _requestFrame = null;
        _paused = true;
        _runId++;
        _redrawRunId = null;
    }

    private void ScheduleLoop()
    {
        var mine = ++_runId;
        var req = _requestFrame;
        if (req is null) return;

        void Frame(double nowMs)
        {
            if (mine != _runId || _paused) return;
            // Fixed-dt mode bypasses FramePacing backpressure; real-time preserves _lastTimestampMs.
            if (!_fixedDt.HasValue && _app.World.GetObjectResource<IFramePacing>(CoreResources.FramePacing)?.Ready() == false)
            {
                req(Frame);
                return;
            }
            try
            {
                var realDt = _lastTimestampMs.HasValue
                    ? Math.Min(MaxStep, Math.Max(0.0, (nowMs - _lastTimestampMs.Value) / 1000.0))
                    : 0.0;
                var stepDt = _app.Mode == AppMode.Edit ? 0.0 : (_fixedDt ?? realDt);
                _app.Step(stepDt);
            }
            catch (Exception ex)
            {
                var reason = $"The Driver paused: a Step failed: {ex.Message}";
                _app.Log.Write(LogLevel.Error, "host", reason);
                SetPaused(true, reason);
                return;
            }
            _lastTimestampMs = nowMs;
            req(Frame);
        }

        req(Frame);
    }

    /// <summary>Coalesces redraw requests while paused into one <see cref="App.Redraw"/> on the next frame.</summary>
    public void Request()
    {
        var req = _requestFrame;
        if (!_paused || req is null || _redrawRunId == _runId) return;
        var mine = _runId;
        _redrawRunId = mine;

        void Frame(double _)
        {
            if (mine != _runId || !_paused) return;
            if (_app.World.GetObjectResource<IFramePacing>(CoreResources.FramePacing)?.Ready() == false)
            {
                req(Frame);
                return;
            }
            _redrawRunId = null;
            try
            {
                _app.Redraw();
            }
            catch (Exception ex)
            {
                _app.Log.Write(LogLevel.Error, "host", $"The Driver could not redraw the paused App: {ex.Message}");
            }
        }

        req(Frame);
    }
}
