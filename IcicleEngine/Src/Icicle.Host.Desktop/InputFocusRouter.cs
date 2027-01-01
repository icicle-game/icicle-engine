using Icicle.Core;

namespace Icicle.Host.Desktop;

/// <summary>Rectangle (in native window coordinates) where an embedded App Window is displayed.</summary>
public readonly record struct InputFocusRect(double X, double Y, double Width, double Height);

/// <summary>Active input focus target routed from the single native OS window.</summary>
public sealed record InputFocus(string AppId, string Window, InputFocusRect? Rect = null);

/// <summary>
/// Routes one native window's <see cref="IHostInput"/> stream to the focused App Window
/// (defaulting to <c>(presenter, "main")</c>), scaling pointer/wheel/drop coordinates to the target
/// Window Texture, swallowing <c>Shift+F1</c> to return focus home, returning focus on outside pointer
/// press or target App disposal, lifting held inputs and IME state on blur, and caching per-App
/// cursor, IME, and pointer-lock outputs while sharing the system clipboard. An App that gets the focus is told which gamepads
/// are there, and what is held on them counts for it once it was let go.
/// </summary>
public sealed class InputFocusRouter
{
    private readonly record struct HostOutput(string Cursor, HostImeState? Ime, bool Locked);

    private static readonly HostOutput DefaultOutput = new("default", null, false);

    private readonly InputFocus _home;
    private readonly IHostInput _native;
    private readonly Func<string, string, (uint Width, uint Height)?> _windowSize;
    private readonly Action<string>? _queued;
    private readonly Dictionary<string, HostOutput> _outputs = new(StringComparer.Ordinal);
    private readonly Dictionary<string, List<HostInputEvent>> _queues = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HeldInputTracker> _held = new(StringComparer.Ordinal);
    private readonly Dictionary<int, GamepadInputEvent> _gamepads = [];
    // What has been held on them since the App got the focus.
    private readonly Dictionary<int, GamepadSnapshot> _gamepadsHeld = [];
    private Dictionary<string, string> _instances = new(StringComparer.Ordinal);
    private InputFocus _focus;
    private bool _windowFocused = true;
    private HostOutput _shown = DefaultOutput;

    public InputFocusRouter(
        string presenterAppId,
        IHostInput native,
        Func<string, string, (uint Width, uint Height)?> windowSize,
        Action<string>? queued = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(presenterAppId);
        ArgumentNullException.ThrowIfNull(native);
        ArgumentNullException.ThrowIfNull(windowSize);
        _home = new InputFocus(presenterAppId, "main");
        _focus = _home;
        _native = native;
        _windowSize = windowSize;
        _queued = queued;
    }

    public InputFocus Home => _home;
    public InputFocus Focus => _focus;

    public IHostInput InputFor(string appId)
    {
        ArgumentException.ThrowIfNullOrEmpty(appId);
        return new RoutedHostInput(this, appId);
    }

    public void Route(IReadOnlyList<HostInputEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        foreach (var ev in events)
        {
            if (ev is FocusInputEvent fe)
                _windowFocused = fe.Focused;
            if (ev is GamepadInputEvent pad)
            {
                if (pad.Connected) _gamepads[pad.GamepadId] = pad;
                else if (_gamepads.Remove(pad.GamepadId)) _gamepadsHeld.Remove(pad.GamepadId);
            }

            if (IsHandback(ev))
            {
                SetFocus(_home);
                continue;
            }

            if (IsOutsidePress(ev))
                SetFocus(_home);

            Deliver(ev);
        }
    }

    public void SetFocus(InputFocus next)
    {
        ArgumentNullException.ThrowIfNull(next);
        if (string.Equals(next.AppId, _focus.AppId, StringComparison.Ordinal) &&
            string.Equals(next.Window, _focus.Window, StringComparison.Ordinal))
        {
            _focus = next;
            return;
        }
        Blur();
        Enter(next);
    }

    /// <summary>Drops state for disposed or rebuilt Apps and hands focus back home when the focused App leaves.</summary>
    public void Retain(IEnumerable<(string AppId, string Instance)> apps)
    {
        ArgumentNullException.ThrowIfNull(apps);
        var previous = _instances;
        var current = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (appId, instance) in apps)
            current[appId] = instance;
        _instances = current;

        bool IsGone(string appId) =>
            !current.TryGetValue(appId, out var inst) ||
            (previous.TryGetValue(appId, out var prev) && !string.Equals(prev, inst, StringComparison.Ordinal));

        foreach (var key in _queues.Keys.Where(IsGone).ToArray()) _queues.Remove(key);
        foreach (var key in _held.Keys.Where(IsGone).ToArray()) _held.Remove(key);
        foreach (var key in _outputs.Keys.Where(IsGone).ToArray()) _outputs.Remove(key);

        if (IsGone(_focus.AppId))
            Enter(current.ContainsKey(_focus.AppId) ? _focus : _home);
    }

    private static bool IsHandback(HostInputEvent ev) =>
        ev is KeyInputEvent ke &&
        ke.Phase == KeyPhase.Down &&
        string.Equals(ke.Code, "F1", StringComparison.Ordinal) &&
        (ke.Modifiers & InputModifier.Shift) != 0;

    private bool IsOutsidePress(HostInputEvent ev)
    {
        if (_focus.Rect is not { } rect || ev is not PointerInputEvent pe || pe.Phase != PointerPhase.Down)
            return false;
        return pe.X < rect.X || pe.Y < rect.Y || pe.X >= rect.X + rect.Width || pe.Y >= rect.Y + rect.Height;
    }

    private HostInputEvent MapEvent(HostInputEvent ev)
    {
        var window = _focus.Window;
        if (_focus.Rect is not { } rect)
            return ev with { Window = window };

        (double Sx, double Sy) Scale()
        {
            var size = _windowSize(_focus.AppId, window);
            if (size is null || rect.Width <= 0 || rect.Height <= 0)
                return (1.0, 1.0);
            return (size.Value.Width / rect.Width, size.Value.Height / rect.Height);
        }

        return ev switch
        {
            PointerInputEvent pe => Scale() is var (sx, sy)
                ? pe with { Window = window, X = (pe.X - rect.X) * sx, Y = (pe.Y - rect.Y) * sy }
                : pe,
            WheelInputEvent we => Scale() is var (sx, sy)
                ? we with { Window = window, X = (we.X - rect.X) * sx, Y = (we.Y - rect.Y) * sy }
                : we,
            DropInputEvent de => Scale() is var (sx, sy)
                ? de with { Window = window, X = (de.X - rect.X) * sx, Y = (de.Y - rect.Y) * sy }
                : de,
            _ => ev with { Window = window },
        };
    }

    private void Deliver(HostInputEvent ev)
    {
        var mapped = MapEvent(ev);
        if (mapped is GamepadInputEvent pad && _gamepadsHeld.ContainsKey(pad.GamepadId))
        {
            var (buttons, axes) = (pad.Buttons, GamepadTracker.NormalizeAxes(pad.Axes));
            InputStateStore.LeaveOutHeld(_gamepadsHeld, pad.GamepadId, ref buttons, axes);
            mapped = pad with { Buttons = buttons, Axes = axes };
        }
        if (TrackerFor(_focus.AppId).Track(mapped))
            QueueFor(_focus.AppId).Add(mapped);
    }

    private void Blur()
    {
        var q = QueueFor(_focus.AppId);
        q.AddRange(TrackerFor(_focus.AppId).Release(_focus.Window));
        if (_windowFocused)
            q.Add(new FocusInputEvent(_focus.Window, false));
    }

    private void Enter(InputFocus next)
    {
        // End any active IME composition in the outgoing App even if the next App also uses IME.
        Show(_shown with { Ime = null });
        _focus = next;
        Show(_outputs.GetValueOrDefault(next.AppId, DefaultOutput));
        if (_windowFocused)
            QueueFor(next.AppId).Add(new FocusInputEvent(next.Window, true));
        foreach (var (id, pad) in _gamepads)
        {
            _gamepadsHeld[id] = new GamepadSnapshot(id, pad.Buttons, GamepadTracker.NormalizeAxes(pad.Axes));
            Deliver(pad);
        }
    }

    private void Show(HostOutput next)
    {
        if (next.Locked != _shown.Locked)
            _native.SetPointerLock("main", next.Locked);
        if (!string.Equals(next.Cursor, _shown.Cursor, StringComparison.Ordinal))
            _native.SetCursor("main", next.Cursor);
        if (!Equals(next.Ime, _shown.Ime))
            _native.SetImeState("main", next.Ime);
        _shown = next;
    }

    private void UpdateOutput(string appId, Func<HostOutput, HostOutput> change)
    {
        var next = change(_outputs.GetValueOrDefault(appId, DefaultOutput));
        _outputs[appId] = next;
        if (string.Equals(_focus.AppId, appId, StringComparison.Ordinal))
            Show(next);
    }

    private IReadOnlyList<HostInputEvent> DrainFor(string appId)
    {
        if (!_queues.TryGetValue(appId, out var q) || q.Count == 0)
            return [];
        var result = q.ToArray();
        q.Clear();
        return result;
    }

    private List<HostInputEvent> QueueFor(string appId)
    {
        _queued?.Invoke(appId);
        if (!_queues.TryGetValue(appId, out var q))
        {
            q = [];
            _queues[appId] = q;
        }
        return q;
    }

    private HeldInputTracker TrackerFor(string appId)
    {
        if (!_held.TryGetValue(appId, out var t))
        {
            t = new HeldInputTracker();
            _held[appId] = t;
        }
        return t;
    }

    private sealed class RoutedHostInput(InputFocusRouter router, string appId) : IHostInput
    {
        public IReadOnlyList<HostInputEvent> Drain() => router.DrainFor(appId);
        public void SetImeState(string window, HostImeState? state) => router.UpdateOutput(appId, o => o with { Ime = state });
        public void SetCursor(string window, string cursor) => router.UpdateOutput(appId, o => o with { Cursor = cursor });
        public void SetPointerLock(string window, bool locked) => router.UpdateOutput(appId, o => o with { Locked = locked });
        public Task<string> ReadClipboardAsync(CancellationToken ct = default) => router._native.ReadClipboardAsync(ct);
        public Task WriteClipboardAsync(string text, CancellationToken ct = default) => router._native.WriteClipboardAsync(text, ct);
    }
}
