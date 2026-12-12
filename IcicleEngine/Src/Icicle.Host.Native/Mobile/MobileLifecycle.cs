using Icicle.Core;

namespace Icicle.Host.Native;

/// <summary>Called on the platform UI thread. A live surface and an active app are independent prerequisites.</summary>
public sealed class MobileLifecycle : IDisposable
{
    private bool _active, _surface, _audioFocus, _audible;
    private AppDriver? _driver;
    private Action<double>? _next;

    public MobileInput Input { get; } = new();
    public bool Running => _active && _surface;
    public bool Audible => _audible;
    public string? FailureCode => _driver?.FailureCode;
    public event Action<bool>? AudioChanged;

    public void Start(App app)
    {
        if (_driver is not null) throw new InvalidOperationException("Mobile driver already started.");
        _driver = AppDriver.Start(app, next => _next = next, new DriveOptions(Paused: !Running));
    }

    public void SetActive(bool active) => Transition(active, _surface);
    public void SetSurfaceReady(bool ready) => Transition(_active, ready);
    public void SetAudioFocus(bool focused)
    {
        _audioFocus = focused;
        SyncAudio();
    }

    private void SyncAudio()
    {
        bool audible = Running && _audioFocus && FailureCode is null;
        if (_audible == audible) return;
        _audible = audible;
        AudioChanged?.Invoke(audible);
    }

    private void Transition(bool active, bool surface)
    {
        bool was = Running;
        bool background = _active && !active;
        (_active, _surface) = (active, surface);
        if (was != Running || background) Input.Focus(Running, background);
        if (was != Running && _driver is { FailureCode: null } driver)
        {
            if (Running) driver.Resume();
            else
            {
                driver.Pause();
                _next = null;
            }
        }
        SyncAudio();
    }

    public bool Frame(double monotonicMs)
    {
        if (!Running || _next is not { } callback) return false;
        _next = null;
        callback(monotonicMs);
        if (FailureCode is not null) SyncAudio();
        return true;
    }

    public void Dispose()
    {
        SetActive(false);
        _driver?.Stop();
        _driver = null;
        _next = null;
    }
}
