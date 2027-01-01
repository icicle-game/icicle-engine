using System.Runtime.CompilerServices;

namespace Icicle.Core;

/// <summary>Backpressure gate polled only by the real-time <see cref="AppDriver"/>.</summary>
public interface IFramePacing
{
    bool Ready();
}

/// <summary>Makes one Step.</summary>
public delegate void MakeStep(StepPlan step);

/// <summary>Says which Steps a Play App makes, in place of the clock, so that all players of one round make the same.</summary>
public interface IStepSource
{
    /// <summary>
    /// Called for each frame with the seconds since the one before, and for a Step that is asked for by hand. It has <paramref name="step"/> make every Step that is due:
    /// none, one or several, of which only the last needs to be drawn.
    /// </summary>
    void Advance(double elapsed, MakeStep step);

    /// <summary>Whether no Step is due for longer. The picture is drawn again meanwhile, and a System of <see cref="CoreSchedules.Extract"/> can say why.</summary>
    bool StandsStill => false;

    /// <summary>
    /// Whether others have the same World, which nothing but a Step may change then: while the game is paused, only Systems of
    /// <see cref="CoreSchedules.Extract"/> and <see cref="CoreSchedules.Render"/> run.
    /// </summary>
    bool IsShared => false;
}

/// <summary>
/// Requests a single coalesced <see cref="App.Redraw"/> on the next frame while paused, or one Step of a running
/// on-demand App.
/// </summary>
public interface IRedrawRequest
{
    void Request();
}

public sealed record DriveOptions(
    bool Paused = false,
    double? FixedDt = null,
    Action<bool, string?>? OnPausedChange = null,
    bool OnDemand = false);

/// <summary>
/// Frame-loop driver supporting real-time stepping (capped at <see cref="MaxStep"/> = 0.1s) with
/// <see cref="IFramePacing"/> backpressure, fixed-dt stepping (bypassing backpressure), Edit Mode
/// zero-dt stepping, the Steps of an <see cref="IStepSource"/> in their place, auto-pause on exception, and coalesced <see cref="IRedrawRequest"/> redraws.
/// An <see cref="DriveOptions.OnDemand"/> driver steps a running App only when something requests a frame;
/// a Step that follows an idle gap gets dt 0.
/// </summary>
public sealed class AppDriver : IRedrawRequest
{
    public const double MaxStep = 0.1;

    private static readonly ConditionalWeakTable<App, AppDriver> ActiveDrivers = new();

    private readonly App _app;
    private readonly MakeStep _step;
    private Action<Action<double>>? _requestFrame;
    private readonly double? _fixedDt;
    private readonly Action<bool, string?>? _onPausedChange;
    private readonly bool _onDemand;
    private bool _paused;
    private int _holds; // touched only in a turn on the App's World
    private Action<double>? _loopFrame;
    private int _stepPending;
    private double? _lastTimestampMs;
    private double? _lastPictureMs; // also across an idle gap, which is none of the game's time
    private long _runId;
    private long? _redrawRunId;

    private AppDriver(App app, Action<Action<double>> requestFrame, DriveOptions options)
    {
        _app = app;
        _step = app.Step;
        _requestFrame = requestFrame;
        _fixedDt = options.FixedDt;
        _onPausedChange = options.OnPausedChange;
        _onDemand = options.OnDemand;
        _paused = options.Paused;
    }

    public bool Paused => _paused;

    /// <summary>A player-facing code for the Step that stopped the driver. Never includes exception text.</summary>
    public string? FailureCode { get; private set; }

    /// <summary>Whether the App is paused; null while nothing drives it and nobody paused or resumed it.</summary>
    public static bool? GetPaused(App app) =>
        ActiveDrivers.TryGetValue(app, out var drv) ? drv._paused : app.PausedUndriven;

    /// <summary>Pauses the Driver of <paramref name="app"/>, or marks an App without one, for <see cref="GetPaused"/>.</summary>
    internal static void Pause(App app)
    {
        if (TryGet(app) is { } driver) driver.Pause();
        else app.PausedUndriven = true;
    }

    /// <summary>Undoes <see cref="Pause(App)"/>.</summary>
    internal static void Resume(App app)
    {
        if (TryGet(app) is { } driver) driver.Resume();
        else app.PausedUndriven = false;
    }

    /// <summary>Ends the run of <paramref name="app"/> as a Step that fails does, so that each Host reports it in the same way.</summary>
    internal static void Fail(App app, string reason) => TryGet(app)?.Fail("", reason);

    private void Fail(string what, string reason)
    {
        FailureCode = $"ICICLE-STEP-{_app.World.GetResource(CoreResources.Time).Frame}";
        _app.Log.Write(LogLevel.Error, "host", $"The Driver paused: {what}{reason}");
        // Also of an App that is paused already, somebody has to hear it.
        _paused = true;
        _onPausedChange?.Invoke(true, reason);
    }

    public static string? GetFailureCode(App app) => TryGet(app)?.FailureCode;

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
        FailureCode = null;
        _app.TryBetweenSteps(() => _app.History?.Show(null));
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
        using var turn = _app.BeginTurn();
        RefuseWhileHeld();
        for (var i = 0; i < frames; i++) Step(dt, dt);
    }

    private IStepSource? Source => _app.Mode == AppMode.Play ? _app.World.GetObjectResource<IStepSource>(CoreResources.StepSource) : null;

    /// <param name="elapsed">The real seconds since the last picture.</param>
    private void Step(double dt, double elapsed)
    {
        _app.Elapsed = elapsed;
        try
        {
            if (Source is not { } source)
            {
                _app.Step(dt);
                return;
            }
            source.Advance(dt, _step);
            if (source.StandsStill) _app.DrawAgain(dt);
        }
        finally
        {
            _app.Elapsed = null;
        }
    }

    /// <summary>
    /// Keeps the App as it is while its next build takes over a copy of its World, until every hold on it is disposed: it steps
    /// neither by frame nor by hand and refuses Inspection writes and control. <see cref="Paused"/> does not change.
    /// A turn under way ends first.
    /// </summary>
    public IDisposable Hold()
    {
        _app.BetweenSteps(() =>
        {
            _app.History?.Show(null);
            _holds++;
        });
        return new Holding(this);
    }

    private sealed class Holding(AppDriver driver) : IDisposable
    {
        private bool _ended;

        public void Dispose() => driver._app.TryBetweenSteps(() =>
        {
            if (_ended) return;
            _ended = true;
            if (--driver._holds > 0) return;
            driver._lastTimestampMs = null;
            if (!driver._paused) driver.ScheduleLoop();
        });
    }

    /// <summary>Throws BadState while the App is held. Called in a turn on the World.</summary>
    internal void RefuseWhileHeld()
    {
        if (_holds == 0) return;
        throw new IcicleError(
            IcicleErrorCodes.BadState,
            "The App is being rebuilt, so a change to it now would be lost.",
            hint: "Try again when the rebuild has ended.");
    }

    public void Stop()
    {
        _requestFrame = null;
        _paused = true;
        _runId++;
        _redrawRunId = null;
        _loopFrame = null;
    }

    private void ScheduleLoop()
    {
        var mine = ++_runId;
        var req = _requestFrame;
        if (req is null) return;

        void Frame(double nowMs)
        {
            if (mine != _runId || _paused || _app.IsDisposed) return;
            // Fixed-dt mode bypasses FramePacing backpressure; real-time preserves _lastTimestampMs.
            if (!_fixedDt.HasValue && _app.World.GetObjectResource<IFramePacing>(CoreResources.FramePacing)?.Ready() == false)
            {
                req(Frame);
                return;
            }
            // Requests made during this Step schedule the next one.
            Volatile.Write(ref _stepPending, 0);
            try
            {
                using var turn = _app.BeginTurn();
                if (_holds > 0) return;
                double Since(double? last) => _fixedDt ?? (last is { } at ? Math.Min(MaxStep, Math.Max(0.0, (nowMs - at) / 1000.0)) : 0.0);
                Step(_app.Mode == AppMode.Edit ? 0.0 : Since(_lastTimestampMs), Since(_lastPictureMs));
                _lastPictureMs = nowMs;
            }
            catch (Exception ex)
            {
                // Disposed under this Frame: its World is gone, and nothing is left to pause or report to.
                if (_app.IsDisposed) return;
                Fail("a Step failed: ", ex.Message);
                return;
            }
            // The Step paused the App: another frame now would take the place of a redraw that was asked for since.
            if (_paused) return;
            if (!_onDemand)
            {
                _lastTimestampMs = nowMs;
                req(Frame);
            }
            else
            {
                // Nothing asked for the next frame: the App goes idle and its next Step starts from dt 0.
                _lastTimestampMs = Volatile.Read(ref _stepPending) == 1 ? nowMs : null;
            }
        }

        _loopFrame = Frame;
        Volatile.Write(ref _stepPending, 1);
        req(Frame);
    }

    /// <summary>
    /// Coalesces requests into one <see cref="App.Redraw"/> on the next frame while paused, or into one Step while
    /// running on demand; a continuously running App ignores them.
    /// </summary>
    public void Request()
    {
        var req = _requestFrame;
        if (req is null) return;
        if (!_paused)
        {
            if (_onDemand && _loopFrame is { } loop && Interlocked.Exchange(ref _stepPending, 1) == 0)
                req(loop);
            return;
        }
        if (_redrawRunId == _runId) return;
        var mine = _runId;
        _redrawRunId = mine;

        void Frame(double _)
        {
            if (mine != _runId || !_paused || _app.IsDisposed) return;
            if (_app.World.GetObjectResource<IFramePacing>(CoreResources.FramePacing)?.Ready() == false)
            {
                req(Frame);
                return;
            }
            _redrawRunId = null;
            try
            {
                // On a page the frames come on any thread, and the Step that asked for this one may still run.
                using var turn = _app.BeginTurn();
                if (Source is { IsShared: true }) _app.DrawAgain(0);
                else _app.Redraw();
            }
            catch (Exception ex)
            {
                if (_app.IsDisposed) return;
                _app.Log.Write(LogLevel.Error, "host", $"The Driver could not redraw the paused App: {ex.Message}");
            }
        }

        req(Frame);
    }
}
